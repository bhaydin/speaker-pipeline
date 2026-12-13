#Requires -Version 7.2
# All app settings in this test are synthetic. No Azure connection is used.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../release-settings.ps1')

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    try { $null = & $Action }
    catch {
        if ($_.Exception.Message -notlike $Reason -or $_.Exception.Message -match 'fixture-private') {
            throw 'Unexpected or unsafe release error.'
        }
        return
    }
    throw "Expected rejection matching '$Reason'."
}

# Guard the real input on every PR, before main CI can copy it into the artifact.
$package = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../infra/functions.settings.json') -Raw
$null = ConvertTo-ReleaseSettings -Json $package

$old = '{"Search__Enabled":"false","SEARCH__provider":"GoogleProgrammableSearch","Search__MaxQueriesPerRun":"10"}'
Assert-Rejected { ConvertTo-ReleaseSettings $old } '*search setting*'
$copy = ConvertTo-ReleaseSettings $old -Legacy
if ($copy.Count -ne 1 -or $copy.Search__MaxQueriesPerRun -ne '10') { throw 'Incorrect legacy settings copy.' }
Assert-Rejected { ConvertTo-ReleaseSettings ($old.Replace('false','true')) -Legacy } 'Unrecognized legacy*'
Assert-Rejected { ConvertTo-ReleaseSettings ($old.Replace('GoogleProgrammableSearch','Tavily')) -Legacy } 'Unrecognized legacy*'
Assert-Rejected { ConvertTo-ReleaseSettings '{"Search__Enabled":"false"}' -Legacy } 'Unrecognized legacy*'
Assert-Rejected { ConvertTo-ReleaseSettings '{"Search__Enabled":"true","Search__Enabled":"false"}' -Legacy } 'Expected unique*'
foreach ($key in 'Search__CheckOnly', 'sEaRcH:TavilyApiKey', 'Search__ApiKey', 'SEARCH__CX',
    'Search__Provider', 'Search__Enabled', 'Maintenance__FreezeWrites', 'AzureWebJobs.Example.Disabled') {
    $bad = @{ $key = 'fixture-private' } | ConvertTo-Json
    Assert-Rejected { ConvertTo-ReleaseSettings $bad } 'Release includes*'
    Assert-Rejected { ConvertTo-ReleaseSettings $bad -Legacy } '*setting*'
}

$runner = $env:RUNNER_TEMP
$fixture = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N')))
Push-Location -LiteralPath $fixture.FullName
try {
    $env:RUNNER_TEMP = $fixture.FullName
    $null = New-Item -ItemType Directory -Path release
    function Write-FixtureSettings([string]$Enabled = 'true') {
        Set-Content -LiteralPath api-settings.json -Value '[{"name":"Maintenance__Enabled","value":"false"}]'
        @(
            @{ name = 'search__Enabled'; value = $Enabled }
            @{ name = 'Search__Provider'; value = 'Tavily' }
            @{ name = 'Search__CheckOnly'; value = 'true' }
            @{ name = 'Search__TavilyApiKey'; value = 'fixture-private' }
            @{ name = 'Search__Queries__0'; value = 'fixture-private' }
        ) | ConvertTo-Json | Set-Content -LiteralPath functions-settings.json
    }
    Set-Content -LiteralPath release/release.json -Value '{"sha":"legacy"}'
    Write-FixtureSettings
    Assert-Rejected { Save-ReleaseControls } 'Disable search*'
    Write-FixtureSettings 'false'
    Save-ReleaseControls

    Set-Content -LiteralPath release/release.json -Value '{"sha":"new","searchCheckOnly":true}'
    Write-FixtureSettings
    Save-ReleaseControls
    $snapshot = Get-Content -LiteralPath functions-controls.json -Raw
    if ($snapshot -match 'fixture-private' -or ($snapshot | ConvertFrom-Json).Count -ne 3) {
        throw 'Incorrect search control projection.'
    }
    Write-FixtureSettings
    Save-ReleaseControls -After
    Write-FixtureSettings 'false'
    Assert-Rejected { Save-ReleaseControls -After } 'Operator controls changed*'
}
finally {
    $env:RUNNER_TEMP = $runner
    Pop-Location
    if ((Resolve-Path -LiteralPath $fixture.FullName).Path -eq $fixture.FullName) {
        Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
    }
}
Write-Output 'Release settings checks passed.'
