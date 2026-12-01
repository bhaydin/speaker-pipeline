#Requires -Version 7.2
# Hermetic Graph/CLI contract test. All objects and IDs exist only in this process.
$ErrorActionPreference = 'Stop'
$directory = @{ Apps = @{}; Principals = @{}; Writes = 0; Tenant = [Guid]::NewGuid().ToString(); Subscription = [Guid]::NewGuid().ToString() }
$configure = Join-Path $PSScriptRoot '../configure-planning-identity.ps1'
$parameters = @{ SubscriptionId = $directory.Subscription; OwnerTenantId = $directory.Tenant; SiteOrigin = 'https://owner.example.test' }

function Write-FixtureJson($Object) { $Object | ConvertTo-Json -Depth 16 -Compress }
function Assert-Fixture($Condition, [string]$Message) { if (!$Condition) { throw $Message } }

function az {
    $arguments = @($args)
    Assert-Fixture ($arguments[$arguments.IndexOf('--subscription') + 1] -ceq $directory.Subscription) 'Missing subscription binding.'
    $global:LASTEXITCODE = 0
    if ($arguments[1] -eq 'show') { Write-FixtureJson @{ id = $directory.Subscription; tenantId = $directory.Tenant }; return }
    if ($arguments[1] -eq 'get-access-token') {
        Write-FixtureJson @{ subscription = $directory.Subscription; tenant = $directory.Tenant; accessToken = 'synthetic-test-only' }
        return
    }
    throw 'Unexpected Azure command.'
}

function Invoke-RestMethod {
    param($Uri, $Method, $Authentication, $Token, $MaximumRedirection, $SkipHttpErrorCheck, $StatusCodeVariable,
        $ErrorAction, $Body, $ContentType, $Headers)
    Assert-Fixture ($Authentication -ceq 'Bearer' -and $Token -is [SecureString] -and $MaximumRedirection -eq 0) 'Missing bound credential.'
    Assert-Fixture ($Uri.StartsWith('https://graph.microsoft.com/v1.0/')) 'Unexpected Graph host.'
    Set-Variable -Name $StatusCodeVariable -Value 200 -Scope 1
    $url = [Uri]::UnescapeDataString($Uri).Substring('https://graph.microsoft.com/v1.0/'.Length)
    $path = $url.Split('?')[0]
    if ($method -eq 'GET') {
        if ($path -eq 'organization') { return @{ value = @(@{ id = $directory.Tenant }) } }
        if ($path -eq 'applications' -and $url -match "displayName eq '([^']+)'") {
            $name = $Matches[1]
            return @{ value = @($directory.Apps.Values | Where-Object { $_.displayName -ceq $name }) }
        }
        if ($path -match "^applications\(uniqueName='([^']+)'\)$") { $found = $directory.Apps[$Matches[1]] }
        elseif ($path -match "^servicePrincipals\(appId='([^']+)'\)$") { $found = $directory.Principals[$Matches[1]] }
        elseif ($path -match '/(appRoleAssignments|oauth2PermissionGrants)$') { return @{ value = @() } }
        else { throw "Unexpected read $path" }
        if (!$found) { Set-Variable -Name $StatusCodeVariable -Value 404 -Scope 1; return }
        return $found
    }
    Assert-Fixture ($method -eq 'PATCH') 'Unexpected Graph mutation method.'
    $body = $body | ConvertFrom-Json -AsHashtable
    $directory.Writes++
    if ($path -match "^applications\(uniqueName='([^']+)'\)$") {
        $key = $Matches[1]
        Assert-Fixture (!$directory.Apps.ContainsKey($key) -and $Headers.Prefer -eq 'create-if-missing') 'Unexpected registration upsert.'
        $directory.Apps[$key] = @{ id = [Guid]::NewGuid().ToString(); appId = [Guid]::NewGuid().ToString()
            uniqueName = $key; displayName = $body.displayName; signInAudience = $body.signInAudience }
        return
    }
    if ($path -match '^applications/([^/]+)$') {
        $id = $Matches[1]
        $app = $directory.Apps.Values | Where-Object { $_.id -ceq $id }
        foreach ($key in $body.Keys) { $app[$key] = $body[$key] }
        return
    }
    if ($path -match "^servicePrincipals\(appId='([^']+)'\)$") {
        $id = $Matches[1]
        $directory.Principals[$id] = @{ id = [Guid]::NewGuid().ToString(); appId = $id; appOwnerOrganizationId = $directory.Tenant
            accountEnabled = $true; servicePrincipalType = 'Application' }
        return
    }
    throw "Unexpected mutation $path"
}

$preview = & $configure @parameters
Assert-Fixture ($preview.Mode -eq 'Preview' -and $directory.Writes -eq 0) 'Preview wrote data.'
$applied = & $configure @parameters -Apply
Assert-Fixture ($applied.TenantId -eq $directory.Tenant -and $applied.Callback -eq 'https://owner.example.test/oauth/complete' -and
    $applied.Audience -and $applied.ClientObjectId -and $applied.ClientId -and $directory.Principals.Count -eq 2) 'Missing registration result.'
$writes = $directory.Writes
$again = & $configure @parameters -Apply
Assert-Fixture ($again.Audience -eq $applied.Audience -and $again.ClientId -eq $applied.ClientId -and $directory.Writes -eq $writes) 'Second apply was not idempotent.'
$parameters.OwnerTenantId = [Guid]::NewGuid()
$failed = $false
try { & $configure @parameters -Apply } catch { $failed = $_.Exception.Message -like '*tenant do not match*' }
Assert-Fixture ($failed -and $directory.Writes -eq $writes) 'Tenant mismatch did not stop writes.'
$parameters.OwnerTenantId = $directory.Tenant
$directory.Apps['speaker-pipeline-planning-site'].web.redirectUris = @('https://other.example.test/oauth/complete')
$failed = $false
try { & $configure @parameters -Apply } catch { $failed = $_.Exception.Message -like '*incompatible redirect*' }
Assert-Fixture ($failed -and $directory.Writes -eq $writes) 'Incompatible client was silently adopted.'
Write-Output 'PASS: preview, scoped app and enterprise app creation, second apply, wrong tenant and incompatible callback.'
