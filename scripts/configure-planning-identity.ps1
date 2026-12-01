#Requires -Version 7.2
<#
.SYNOPSIS
Preview or provision the two personal-tenant registrations for the owner-private Planning Site.
.DESCRIPTION
Supply the exact, verified private Site origin, personal subscription and dashboard owner tenant.
Run without -Apply first. With -Apply, only the two named registrations and their enterprise
applications are provisioned. The caller separately configures the Site credential and private app settings.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Guid]$SubscriptionId,
    [Parameter(Mandatory)][Guid]$OwnerTenantId,
    [Parameter(Mandatory)][Uri]$SiteOrigin,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
if ($SubscriptionId -eq [Guid]::Empty -or $OwnerTenantId -eq [Guid]::Empty) { throw 'Supply explicit subscription and owner tenant IDs.' }
if (!$SiteOrigin.IsAbsoluteUri -or $SiteOrigin.Scheme -cne 'https' -or $SiteOrigin.HostNameType -ne 'Dns' -or
    $SiteOrigin.IsLoopback -or $SiteOrigin.AbsolutePath -cne '/' -or $SiteOrigin.Query -or $SiteOrigin.Fragment -or
    $SiteOrigin.UserInfo -or !$SiteOrigin.IsDefaultPort -or !$SiteOrigin.Host.Contains('.') -or $SiteOrigin.OriginalString.Contains('*')) {
    throw 'SiteOrigin must be the exact HTTPS origin of the owner-private Site.'
}
$callback = [Uri]::new($SiteOrigin, '/oauth/complete').AbsoluteUri
$graph = 'https://graph.microsoft.com/v1.0'
$fields = 'id,appId,displayName,uniqueName,signInAudience,appRoles,identifierUris,requiredResourceAccess,api,web,spa,publicClient,isFallbackPublicClient'

function Invoke-Directory([string]$Method, [string]$Path, $Body, [switch]$CreateIfMissing, [switch]$AllowMissing) {
    $request = @{ Uri = "$graph/$Path"; Method = $Method; Authentication = 'Bearer'; Token = $graphToken
        MaximumRedirection = 0; SkipHttpErrorCheck = $true; StatusCodeVariable = 'httpStatus'; ErrorAction = 'Stop' }
    if ($null -ne $Body) { $request.ContentType = 'application/json'; $request.Body = $Body | ConvertTo-Json -Depth 12 -Compress }
    if ($CreateIfMissing) { $request.Headers = @{ Prefer = 'create-if-missing' } }
    $response = Invoke-RestMethod @request
    if ($httpStatus -eq 404 -and $AllowMissing) { return }
    if ($httpStatus -lt 200 -or $httpStatus -ge 300) {
        throw "Microsoft Graph $Method failed with HTTP $httpStatus for $($Path.Split('?')[0]). Inspect directory access and rerun preview."
    }
    if ($response) { return $response }
}

function Find-Registration([string]$Name, [string]$Key) {
    $filter = [Uri]::EscapeDataString("displayName eq '$Name'")
    $matches = Invoke-Directory GET "applications?%24filter=$filter&%24select=id,uniqueName"
    if ($matches.'@odata.nextLink' -or $matches.value.Count -gt 1) { throw "Ambiguous application name '$Name'." }
    $app = Invoke-Directory GET "applications(uniqueName='$Key')?%24select=$fields" -AllowMissing
    if (($matches.value.Count -eq 1 -and $matches.value[0].id -ne $app.id) -or
        ($app -and ($app.displayName -cne $Name -or $app.uniqueName -cne $Key))) {
        throw "An existing registration conflicts with the dedicated identity for '$Name'."
    }
    return $app
}

function Assert-Base($App) {
    if (!$App) { return }
    if ($App.signInAudience -cne 'AzureADMyOrg' -or $App.appRoles.Count -or $App.api.preAuthorizedApplications.Count -or
        $App.api.knownClientApplications.Count -or $App.api.acceptMappedClaims -or $App.isFallbackPublicClient -or
        $App.spa.redirectUris.Count -or $App.publicClient.redirectUris.Count -or $App.web.implicitGrantSettings.enableAccessTokenIssuance -or
        $App.web.implicitGrantSettings.enableIdTokenIssuance) { throw "Incompatible settings on '$($App.displayName)'." }
}

function Assert-Resource($Resource) {
    Assert-Base $Resource
    if (!$Resource) { return }
    $scopes = $Resource.api.oauth2PermissionScopes
    if ($Resource.web.redirectUris.Count -or $Resource.requiredResourceAccess.Count -or $scopes.Count -gt 1 -or
        ($scopes.Count -eq 1 -and ($scopes[0].value -cne 'Planning.Manage' -or !$scopes[0].isEnabled -or $scopes[0].type -cne 'User')) -or
        ($null -ne $Resource.api.requestedAccessTokenVersion -and $Resource.api.requestedAccessTokenVersion -ne 2) -or
        $Resource.identifierUris.Count -gt 1 -or ($Resource.identifierUris.Count -eq 1 -and $Resource.identifierUris[0] -cne "api://$($Resource.appId)")) {
        throw 'The resource registration has an incompatible scope, audience, token version or platform.'
    }
}

function Assert-Client($Client, $Resource) {
    Assert-Base $Client
    if (!$Client) { return }
    $required = $Client.requiredResourceAccess
    $scope = $Resource.api.oauth2PermissionScopes
    if ($Client.identifierUris.Count -or $Client.api.oauth2PermissionScopes.Count -or $Client.web.redirectUris.Count -gt 1 -or
        ($Client.web.redirectUris.Count -eq 1 -and $Client.web.redirectUris[0] -cne $callback) -or $required.Count -gt 1 -or
        ($required.Count -eq 1 -and ($scope.Count -ne 1 -or $required[0].resourceAppId -ne $Resource.appId -or
            $required[0].resourceAccess.Count -ne 1 -or $required[0].resourceAccess[0].type -cne 'Scope' -or
            $required[0].resourceAccess[0].id -ne $scope[0].id))) {
        throw 'The Site registration has an incompatible redirect URI or requested permission.'
    }
}

function Ensure-Registration($App, [string]$Name, [string]$Key) {
    if ($App) { return $App }
    # Graph's immutable alternate key keeps concurrent or interrupted creates bound to one registration.
    $null = Invoke-Directory PATCH "applications(uniqueName='$Key')" @{ displayName = $Name; signInAudience = 'AzureADMyOrg' } -CreateIfMissing
    $created = Find-Registration $Name $Key
    if (!$created) { throw "Cannot verify the new registration '$Name'." }
    return $created
}

function Find-Principal($App) {
    if (!$App) { return }
    $path = "servicePrincipals(appId='$($App.appId)')"
    $sp = Invoke-Directory GET "$($path)?%24select=id,appId,appOwnerOrganizationId,accountEnabled,servicePrincipalType" -AllowMissing
    if ($sp -and ($sp.appId -ne $App.appId -or $sp.appOwnerOrganizationId -ne $OwnerTenantId.ToString() -or
        !$sp.accountEnabled -or $sp.servicePrincipalType -cne 'Application')) { throw "Unexpected enterprise application for '$($App.displayName)'." }
    return $sp
}

function Ensure-Principal($App) {
    $sp = Find-Principal $App
    if (!$sp) {
        $null = Invoke-Directory PATCH "servicePrincipals(appId='$($App.appId)')" @{ displayName = $App.displayName } -CreateIfMissing
        $sp = Find-Principal $App
        if (!$sp) { throw "Cannot verify the enterprise application for '$($App.displayName)'." }
    }
}

$rawAccount = & az account show --subscription $SubscriptionId.ToString() --query '{id:id,tenantId:tenantId}' --output json --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Cannot read the specified personal subscription.' }
$account = $rawAccount -join [Environment]::NewLine | ConvertFrom-Json
if ($account.id -ne $SubscriptionId.ToString() -or $account.tenantId -ne $OwnerTenantId.ToString()) { throw 'Subscription and owner tenant do not match.' }
# az rest can acquire its Graph token from the default tenant even with --subscription. Scope token acquisition
# explicitly, check both returned identifiers, and supply the bearer to Graph within this process.
$tokenText = & az account get-access-token --subscription $SubscriptionId.ToString() --resource-type ms-graph --output json --only-show-errors
if ($LASTEXITCODE -ne 0) { throw 'Cannot acquire a Microsoft Graph token for the specified personal subscription.' }
$tokenData = $tokenText -join [Environment]::NewLine | ConvertFrom-Json
if (!$tokenData.accessToken -or $tokenData.tenant -ne $OwnerTenantId.ToString() -or $tokenData.subscription -ne $SubscriptionId.ToString()) {
    throw 'The Microsoft Graph credential does not match the specified subscription and owner tenant.'
}
$graphToken = ConvertTo-SecureString $tokenData.accessToken -AsPlainText -Force
$tokenData = $null
$tokenText = $null
$organization = Invoke-Directory GET 'organization?%24select=id'
if ($organization.value.Count -ne 1 -or $organization.value[0].id -ne $OwnerTenantId.ToString()) { throw 'Microsoft Graph is connected to a different tenant.' }

$resourceName = 'Speaker Pipeline Planning API'
$clientName = 'Speaker Pipeline Planning Site'
$resourceKey = 'speaker-pipeline-planning-api'
$clientKey = 'speaker-pipeline-planning-site'
$resource = Find-Registration $resourceName $resourceKey
$client = Find-Registration $clientName $clientKey
Assert-Resource $resource
Assert-Client $client $resource
$resourceSp = Find-Principal $resource
$clientSp = Find-Principal $client
if ($clientSp) {
    $roles = Invoke-Directory GET "servicePrincipals/$($clientSp.id)/appRoleAssignments?%24select=id"
    if ($roles.value.Count -or $roles.'@odata.nextLink') { throw 'The Site already holds an application permission.' }
    $grants = Invoke-Directory GET "servicePrincipals/$($clientSp.id)/oauth2PermissionGrants?%24select=resourceId,scope"
    if ($grants.'@odata.nextLink') { throw 'The existing Site grants require review.' }
    foreach ($grant in $grants.value) {
        if ($grant.resourceId -ne $resourceSp.id -or @($grant.scope.Split(' ', [StringSplitOptions]::RemoveEmptyEntries) |
            Where-Object { $_ -cnotin @('Planning.Manage', 'openid', 'profile', 'email', 'offline_access') }).Count) {
            throw 'The Site holds an unexpected delegated grant.'
        }
    }
}

if ($Apply) {
    $resource = Ensure-Registration $resource $resourceName $resourceKey
    Assert-Resource $resource
    if (!$resource.identifierUris.Count -or !$resource.api.oauth2PermissionScopes.Count -or $resource.api.requestedAccessTokenVersion -ne 2) {
        $scopes = $resource.api.oauth2PermissionScopes
        if (!$scopes.Count) {
            $scopeBytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$($resource.appId)/Planning.Manage"))
            $scopes = @(@{ id = [Guid]::new([byte[]]$scopeBytes[0..15]).ToString(); value = 'Planning.Manage'; type = 'User'; isEnabled = $true
                adminConsentDisplayName = 'Manage the speaking backlog as its owner'; userConsentDisplayName = 'Manage your speaking backlog'
                adminConsentDescription = 'Read and update speaking opportunities on behalf of the signed-in owner.'
                userConsentDescription = 'Allow the private Site to read and update your speaking opportunities.' })
        }
        $null = Invoke-Directory PATCH "applications/$($resource.id)" @{
            identifierUris = @("api://$($resource.appId)"); api = @{ requestedAccessTokenVersion = 2; oauth2PermissionScopes = $scopes }
        }
    }
    $resource = Find-Registration $resourceName $resourceKey
    Assert-Resource $resource
    if ($resource.api.oauth2PermissionScopes.Count -ne 1 -or $resource.identifierUris.Count -ne 1 -or $resource.api.requestedAccessTokenVersion -ne 2) {
        throw 'The resource registration is awaiting verification. Re-run preview before resuming.'
    }
    Ensure-Principal $resource
    $client = Ensure-Registration $client $clientName $clientKey
    Assert-Client $client $resource
    if (!$client.web.redirectUris.Count -or !$client.requiredResourceAccess.Count) {
        $null = Invoke-Directory PATCH "applications/$($client.id)" @{
            web = @{ redirectUris = @($callback) }
            requiredResourceAccess = @(@{ resourceAppId = $resource.appId
                resourceAccess = @(@{ id = $resource.api.oauth2PermissionScopes[0].id; type = 'Scope' }) })
        }
    }
    $client = Find-Registration $clientName $clientKey
    Assert-Client $client $resource
    if ($client.web.redirectUris.Count -ne 1 -or $client.requiredResourceAccess.Count -ne 1) {
        throw 'The Site registration is awaiting verification. Re-run preview before resuming.'
    }
    Ensure-Principal $client
}

[pscustomobject]@{
    Mode = $(if ($Apply) { 'Applied' } else { 'Preview' })
    TenantId = $OwnerTenantId.ToString()
    Audience = $resource.appId
    ClientId = $client.appId
    ClientObjectId = $client.id
    Callback = $callback
    Scope = $(if ($resource) { "api://$($resource.appId)/Planning.Manage" })
    ResourceRegistrationExists = [bool]$resource
    SiteRegistrationExists = [bool]$client
}
