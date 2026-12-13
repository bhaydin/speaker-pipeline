#Requires -Version 7.2
# CI calls this without -Legacy. Only a verified pre-check-only artifact can carry
# the old, disabled Google defaults. Never include setting values in diagnostics.
function ConvertTo-ReleaseSettings {
    param([string]$Json, [switch]$Legacy)

    try { $document = [System.Text.Json.JsonDocument]::Parse($Json) }
    catch { throw 'Invalid Functions settings JSON.' }
    try {
        if ($document.RootElement.ValueKind -ne 'Object') { throw 'Expected a Functions settings object.' }
        $settings = [ordered]@{}
        $legacyDefaults = @{}
        foreach ($entry in $document.RootElement.EnumerateObject()) {
            $name = $entry.Name
            if ($entry.Value.ValueKind -ne 'String' -or $settings.Contains($name) -or $legacyDefaults.Contains($name)) {
                throw 'Expected unique string settings.'
            }
            $value = $entry.Value.GetString()
            $key = $name.Replace(':', '__')
            if ($key -match '^(Maintenance__|Notifications__|Telegram__Enabled$|Storage__(OpportunitiesEnabled|OpportunitiesProvisioned|CatalogProvisioned|OperationsProvisioned)$|Pipeline__OpportunitiesEnabled$|ScoringAgent__CatalogEnabled$|Catalog__Enabled$|Dashboard__Enabled$|AzureWebJobs\.)') {
                throw 'Release includes an operator-controlled setting.'
            }
            if ($Legacy -and $name -match '^Search__(Enabled|Provider)$') {
                $legacyDefaults[$name] = $value
                continue
            }
            # Allow only the public query configuration. Search credentials,
            # provider selection and all switches stay out of every package.
            if ($key -match '^Search(__|$)' -and $key -notmatch '^Search__(Endpoint|MaxResultsPerQuery|MaxQueriesPerRun|MinCandidateConfidence|RespectRobots|DateRestrict|Queries__\d+)$') {
                throw 'Release includes a private or operator-controlled search setting.'
            }
            $settings[$name] = $value
        }
        if ($legacyDefaults.Count -and ($legacyDefaults.Search__Enabled -ne 'false' -or
            $legacyDefaults.Search__Provider -ne 'GoogleProgrammableSearch')) {
            throw 'Unrecognized legacy search settings.'
        }
        return $settings
    }
    finally { $document.Dispose() }
}

function Get-ReleaseControls {
    param([object[]]$Settings, [switch]$Legacy)

    # A legacy host ignores check-only mode, so require search off before rollback.
    foreach ($setting in $Settings) {
        $key = $setting.name.Replace(':', '__')
        if ($Legacy -and $key -eq 'Search__Enabled' -and $setting.value -ne 'false') {
            throw 'Disable search before deploying a legacy Functions package.'
        }
        if ($key -match '^(Search__(Enabled|Provider|CheckOnly)|Maintenance__(Enabled|FreezeWrites)|Notifications__(SuppressEmptyScheduledRuns|Email__Enabled)|Telegram__Enabled|Storage__(OpportunitiesEnabled|OpportunitiesProvisioned|CatalogProvisioned|OperationsProvisioned)|Pipeline__OpportunitiesEnabled|ScoringAgent__CatalogEnabled|Catalog__Enabled|Dashboard__Enabled|AzureWebJobs\..*\.Disabled)$') {
            $setting
        }
    }
}

function Test-LegacyRelease {
    $manifest = Get-Content -LiteralPath release/release.json -Raw | ConvertFrom-Json
    if ($manifest.PSObject.Properties.Name -notcontains 'searchCheckOnly') { return $true }
    if ($manifest.searchCheckOnly -isnot [bool] -or !$manifest.searchCheckOnly) { throw 'Invalid search capability marker.' }
    return $false
}

function Save-ReleaseControls {
    param([switch]$After)

    if (!$env:RUNNER_TEMP) { throw 'Runner temporary directory is required.' }
    try {
        $legacy = Test-LegacyRelease
        foreach ($app in 'api', 'functions') {
            $path = "$env:RUNNER_TEMP/$app-settings.json"
            $snapshot = "$env:RUNNER_TEMP/$app-controls.json"
            try { $current = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -NoEnumerate -ErrorAction Stop }
            catch { throw "Cannot read $app controls." }
            if ($current -isnot [array] -or !$current.Count) { throw "Missing $app app settings." }
            $controls = @(Get-ReleaseControls -Settings $current -Legacy:($legacy -and $app -eq 'functions') | Sort-Object name)
            $json = ConvertTo-Json -InputObject $controls -Compress
            if (!$After) {
                Set-Content -LiteralPath $snapshot -Value $json -NoNewline
            }
            elseif ((Get-Content -LiteralPath $snapshot -Raw) -cne $json) {
                throw "Operator controls changed on $app."
            }
        }
    }
    finally {
        # Full app settings can contain secrets. Never print or upload them.
        Remove-Item -LiteralPath "$env:RUNNER_TEMP/api-settings.json", "$env:RUNNER_TEMP/functions-settings.json" -ErrorAction SilentlyContinue
    }
}
