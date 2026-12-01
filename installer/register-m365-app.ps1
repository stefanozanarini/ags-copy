<#
.SYNOPSIS
    Registers the AGS-Copy app in a customer's Entra tenant, for OneDrive and SharePoint jobs.
.DESCRIPTION
    A tenant administrator signs in once. The script then:
      - creates the app "AGS-Copy" (or updates the one with that name): a public client with the
        redirect URI http://localhost, for a user's sign-in from AGS-Copy;
      - grants the delegated permissions Files.ReadWrite.All, Sites.ReadWrite.All, User.Read and
        offline_access for the whole organization (admin consent); with -ReadOnly, Files.Read.All and
        Sites.Read.All instead: an app for job sources only, which cannot change anything;
      - with -AppOnly: creates a certificate in LocalMachine\My of this computer (run it on the PC
        where AGS-Copy runs, as administrator), adds it to the app, and grants the application
        permission Sites.Selected, with write access to the -Sites and read access to the -ReadSites;
        with -AllSites instead, Sites.ReadWrite.All and Files.ReadWrite.All on every site and OneDrive
        (Sites.Read.All and Files.Read.All with -ReadOnly);
      - with -AzureVm (and -AppOnly): creates in the -Subscription the role "AGS-Copy VM backup" (read VMs
        and disks; create, read, open and delete snapshots, nothing else) and gives it to the app on each of
        the -ResourceGroups, for backups of Azure VMs. That part needs the Az.Accounts module;
      - prints the tenant ID, client ID and certificate thumbprint to enter in AGS-Copy
        (Microsoft 365... > Add account).
    Running it again is safe: what is already there is kept.
    It needs the Microsoft.Graph.Authentication module (Install-Module Microsoft.Graph.Authentication).
.EXAMPLE
    .\register-m365-app.ps1 -TenantId contoso.onmicrosoft.com
    Users sign in from AGS-Copy (delegated access).
.EXAMPLE
    .\register-m365-app.ps1 -TenantId contoso.onmicrosoft.com -Name 'AGS-Copy (read only)' -ReadOnly -AppOnly -AllSites
    App-only access that can only read every site and OneDrive: for jobs that back them up elsewhere.
.EXAMPLE
    .\register-m365-app.ps1 -TenantId contoso.onmicrosoft.com -AppOnly -Sites https://contoso.sharepoint.com/sites/backup -ReadSites https://contoso.sharepoint.com/sites/finance
    App-only access: writes into the backup site, only reads the finance site (a job source).
.EXAMPLE
    .\register-m365-app.ps1 -TenantId contoso.onmicrosoft.com -AppOnly -AzureVm -Subscription 00000000-0000-0000-0000-000000000000 -ResourceGroups rg-prod
    App-only access for backups of the VMs of the resource group rg-prod.
#>
param(
    [string]$TenantId,
    [string]$Name = 'AGS-Copy',
    [switch]$AppOnly,
    # Sites.Selected: sites the app may write (job destinations).
    [string[]]$Sites = @(),
    # Sites.Selected: sites the app may only read (job sources).
    [string[]]$ReadSites = @(),
    # Every site and every user's OneDrive, read and write, instead of the chosen sites.
    [switch]$AllSites,
    # Read permissions only: the app can be the source of jobs, never their destination.
    [switch]$ReadOnly,
    [int]$CertificateYears = 2,
    # Replaces the app's certificates with a new one (they cannot be read back to be kept).
    [switch]$NewCertificate,
    # Backups of Azure VMs: the role on the -ResourceGroups of the -Subscription.
    [switch]$AzureVm,
    [string]$Subscription,
    [string[]]$ResourceGroups = @()
)

$ErrorActionPreference = 'Stop'
$GraphAppId = '00000003-0000-0000-c000-000000000000'
$Delegated = if ($ReadOnly) { @('Files.Read.All', 'Sites.Read.All', 'User.Read', 'offline_access') }
             else { @('Files.ReadWrite.All', 'Sites.ReadWrite.All', 'User.Read', 'offline_access') }

if (($Sites.Count -gt 0 -or $ReadSites.Count -gt 0 -or $AllSites) -and -not $AppOnly) {
    throw '-Sites, -ReadSites and -AllSites are for app-only access: add -AppOnly.'
}
if ($ReadOnly -and $Sites.Count -gt 0) {
    throw '-ReadOnly gives no write access: list the sites in -ReadSites, not -Sites.'
}
if ($AppOnly -and -not $AzureVm -and -not $AllSites -and $Sites.Count -eq 0 -and $ReadSites.Count -eq 0) {
    throw 'App-only access needs the sites it may reach: -Sites and/or -ReadSites, or -AllSites for all of them.'
}
if ($AzureVm -and (-not $AppOnly -or -not $Subscription -or $ResourceGroups.Count -eq 0)) {
    throw '-AzureVm needs -AppOnly (backups run with the certificate), -Subscription and -ResourceGroups.'
}
if ($AzureVm -and -not (Get-Module -ListAvailable -Name Az.Accounts)) {
    throw 'Install the module first: Install-Module Az.Accounts -Scope CurrentUser'
}
if ($AppOnly) {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'The certificate goes in LocalMachine\My, where the AGS-Copy service reads it: run as administrator.'
    }
}
if (-not (Get-Module -ListAvailable -Name Microsoft.Graph.Authentication)) {
    throw 'Install the module first: Install-Module Microsoft.Graph.Authentication -Scope CurrentUser'
}
Import-Module Microsoft.Graph.Authentication

$scopes = @('Application.ReadWrite.All', 'AppRoleAssignment.ReadWrite.All', 'DelegatedPermissionGrant.ReadWrite.All')
if ($Sites.Count -gt 0 -or $ReadSites.Count -gt 0) { $scopes += 'Sites.FullControl.All' }
$connect = @{ Scopes = $scopes; NoWelcome = $true }
if ($TenantId) { $connect.TenantId = $TenantId }
Connect-MgGraph @connect
$TenantId = (Get-MgContext).TenantId

function Graph($Method, $Uri, $Body) {
    $call = @{ Method = $Method; Uri = "https://graph.microsoft.com/v1.0/$Uri" }
    if ($null -ne $Body) {
        $call.Body = ConvertTo-Json -InputObject $Body -Depth 10
        $call.ContentType = 'application/json'
    }
    Invoke-MgGraphRequest @call
}

# Microsoft Graph's own service principal: the ids of the permissions by name.
$graph = Graph GET "servicePrincipals(appId='$GraphAppId')?`$select=id,oauth2PermissionScopes,appRoles"
function ScopeId($value) { ($graph.oauth2PermissionScopes | Where-Object { $_.value -eq $value }).id }
function RoleId($value) { ($graph.appRoles | Where-Object { $_.value -eq $value }).id }

$Roles = @()
if ($AppOnly -and ($AllSites -or $Sites.Count -gt 0 -or $ReadSites.Count -gt 0)) {
    $Roles = if (-not $AllSites) { @('Sites.Selected') }
             elseif ($ReadOnly) { @('Sites.Read.All', 'Files.Read.All') }
             else { @('Sites.ReadWrite.All', 'Files.ReadWrite.All') }
}

$access = @($Delegated | ForEach-Object { @{ id = ScopeId $_; type = 'Scope' } })
$access += @($Roles | ForEach-Object { @{ id = RoleId $_; type = 'Role' } })

# --- The app -----------------------------------------------------------------------------------
$filter = [uri]::EscapeDataString("displayName eq '$($Name.Replace("'", "''"))'")
$existing = (Graph GET "applications?`$filter=$filter&`$select=id,appId,keyCredentials").value
if ($existing.Count -gt 1) { throw "There are $($existing.Count) apps named '$Name': choose another -Name, or remove the extra ones." }
$app = if ($existing.Count -eq 1) { $existing[0] } else { $null }

$definition = @{
    displayName            = $Name
    signInAudience         = 'AzureADMyOrg'
    publicClient           = @{ redirectUris = @('http://localhost') }
    requiredResourceAccess = @(@{ resourceAppId = $GraphAppId; resourceAccess = $access })
}

$thumbprint = $null
if ($AppOnly -and ($null -eq $app -or $app.keyCredentials.Count -eq 0 -or $NewCertificate)) {
    $cert = New-SelfSignedCertificate -Subject "CN=$Name ($TenantId)" -CertStoreLocation 'Cert:\LocalMachine\My' `
        -KeyExportPolicy Exportable -KeySpec Signature -KeyLength 2048 -HashAlgorithm SHA256 `
        -NotAfter (Get-Date).AddYears($CertificateYears)
    $thumbprint = $cert.Thumbprint
    $definition.keyCredentials = @(@{
        type        = 'AsymmetricX509Cert'
        usage       = 'Verify'
        key         = [Convert]::ToBase64String($cert.GetRawCertData())
        displayName = $cert.Subject
    })
    Write-Host "Certificate created in LocalMachine\My: $thumbprint (valid until $($cert.NotAfter.ToString('d')))"
}
elseif ($AppOnly) {
    Write-Host "The app already has a certificate: kept (-NewCertificate makes a new one). Use the thumbprint already entered in AGS-Copy."
}

if ($null -eq $app) {
    $app = Graph POST 'applications' $definition
    Write-Host "App '$Name' created."
}
else {
    Graph PATCH "applications/$($app.id)" $definition | Out-Null
    Write-Host "App '$Name' updated."
}

$sp = (Graph GET "servicePrincipals?`$filter=appId eq '$($app.appId)'&`$select=id").value | Select-Object -First 1
if ($null -eq $sp) {
    # Just created, the app may not be visible yet.
    for ($i = 0; ; $i++) {
        try { $sp = Graph POST 'servicePrincipals' @{ appId = $app.appId }; break }
        catch { if ($i -ge 5) { throw }; Start-Sleep -Seconds 5 }
    }
}

# --- Admin consent ----------------------------------------------------------------------------
$scope = $Delegated -join ' '
$grant = (Graph GET "oauth2PermissionGrants?`$filter=clientId eq '$($sp.id)' and resourceId eq '$($graph.id)' and consentType eq 'AllPrincipals'").value | Select-Object -First 1
if ($null -eq $grant) {
    Graph POST 'oauth2PermissionGrants' @{ clientId = $sp.id; consentType = 'AllPrincipals'; resourceId = $graph.id; scope = $scope } | Out-Null
}
else {
    Graph PATCH "oauth2PermissionGrants/$($grant.id)" @{ scope = $scope } | Out-Null
}
Write-Host "Delegated permissions granted for the organization: $scope"

$assignments = @((Graph GET "servicePrincipals/$($sp.id)/appRoleAssignments").value | Where-Object { $_.resourceId -eq $graph.id })
# Permissions of an earlier run that this one does not ask for (write access, when it is now -ReadOnly) are taken away.
$wanted = @($Roles | ForEach-Object { RoleId $_ })
foreach ($a in $assignments) {
    if ($wanted -notcontains $a.appRoleId) {
        Graph DELETE "servicePrincipals/$($sp.id)/appRoleAssignments/$($a.id)" | Out-Null
        Write-Host "Application permission removed: $(($graph.appRoles | Where-Object { $_.id -eq $a.appRoleId }).value)"
    }
}
$assigned = @($assignments | ForEach-Object { $_.appRoleId })
foreach ($role in $Roles) {
    if ($assigned -contains (RoleId $role)) { continue }
    Graph POST "servicePrincipals/$($sp.id)/appRoleAssignments" @{ principalId = $sp.id; resourceId = $graph.id; appRoleId = RoleId $role } | Out-Null
}
if ($Roles.Count -gt 0) { Write-Host "Application permissions granted: $($Roles -join ', ')" }

# --- Sites.Selected: each site, write or read -------------------------------------------------
function GrantSite($url, $role) {
    $u = [uri]$url
    $path = $u.AbsolutePath.TrimEnd('/')
    $site = if ($path) { Graph GET "sites/$($u.Host):$path`?`$select=id,displayName" } else { Graph GET "sites/$($u.Host)?`$select=id,displayName" }
    $current = (Graph GET "sites/$($site.id)/permissions").value |
        Where-Object { $_.grantedToIdentitiesV2.application.id -eq $app.appId -or $_.grantedToIdentities.application.id -eq $app.appId }
    $identity = @(@{ application = @{ id = $app.appId; displayName = $Name } })
    if ($current) {
        Graph PATCH "sites/$($site.id)/permissions/$(@($current)[0].id)" @{ roles = @($role) } | Out-Null
    }
    else {
        Graph POST "sites/$($site.id)/permissions" @{ roles = @($role); grantedToIdentities = $identity } | Out-Null
    }
    Write-Host "Site '$($site.displayName)' ($url): $role"
}
foreach ($url in $Sites) { GrantSite $url 'write' }
foreach ($url in $ReadSites) { GrantSite $url 'read' }

# --- Azure VMs: a role that reads VMs and disks and handles snapshots, on each resource group --
if ($AzureVm) {
    Import-Module Az.Accounts
    Connect-AzAccount -Tenant $TenantId -Subscription $Subscription | Out-Null
    function Arm($Method, $Path, $Body) {
        $call = @{ Method = $Method; Path = "$Path" }
        if ($null -ne $Body) { $call.Payload = ConvertTo-Json -InputObject $Body -Depth 10 }
        $r = Invoke-AzRestMethod @call
        if ($r.StatusCode -ge 300) { throw "$Method $Path`: $($r.StatusCode) $($r.Content)" }
        if ($r.Content) { $r.Content | ConvertFrom-Json } else { $null }
    }
    $sub = "/subscriptions/$Subscription"
    $scopes = @($ResourceGroups | ForEach-Object { "$sub/resourceGroups/$_" })
    $roleName = 'AGS-Copy VM backup'
    $filter = [uri]::EscapeDataString("roleName eq '$roleName'")
    $role = (Arm GET "$sub/providers/Microsoft.Authorization/roleDefinitions?`$filter=$filter&api-version=2022-04-01").value | Select-Object -First 1
    $roleId = if ($role) { $role.name } else { [guid]::NewGuid().ToString() }
    $assignable = @($scopes)
    if ($role) { $assignable = @($role.properties.assignableScopes) + $scopes | Select-Object -Unique }
    Arm PUT "$sub/providers/Microsoft.Authorization/roleDefinitions/$roleId`?api-version=2022-04-01" @{
        properties = @{
            roleName         = $roleName
            description      = 'AGS-Copy: backs up Azure VMs from snapshots of their disks. Reads VMs and disks; creates, reads, opens and deletes snapshots.'
            type             = 'CustomRole'
            assignableScopes = @($assignable)
            permissions      = @(@{ actions = @(
                'Microsoft.Compute/virtualMachines/read',
                'Microsoft.Compute/disks/read',
                'Microsoft.Compute/snapshots/read',
                'Microsoft.Compute/snapshots/write',
                'Microsoft.Compute/snapshots/delete',
                'Microsoft.Compute/snapshots/beginGetAccess/action',
                'Microsoft.Compute/snapshots/endGetAccess/action',
                'Microsoft.Resources/subscriptions/resourceGroups/read'
            ); notActions = @() })
        }
    } | Out-Null
    $definitionId = "$sub/providers/Microsoft.Authorization/roleDefinitions/$roleId"
    foreach ($scope in $scopes) {
        $existing = (Arm GET "$scope/providers/Microsoft.Authorization/roleAssignments?`$filter=principalId eq '$($sp.id)'&api-version=2022-04-01").value |
            Where-Object { $_.properties.roleDefinitionId -eq $definitionId -and $_.properties.scope -eq $scope }
        if (-not $existing) {
            # A role just created may take a moment to be usable.
            for ($i = 0; ; $i++) {
                try {
                    Arm PUT "$scope/providers/Microsoft.Authorization/roleAssignments/$([guid]::NewGuid())?api-version=2022-04-01" @{
                        properties = @{ roleDefinitionId = $definitionId; principalId = $sp.id; principalType = 'ServicePrincipal' }
                    } | Out-Null
                    break
                }
                catch { if ($i -ge 6) { throw }; Start-Sleep -Seconds 10 }
            }
        }
        Write-Host "Role '$roleName' on $scope"
    }
}

Write-Host ''
Write-Host 'Enter these in AGS-Copy, Microsoft 365... > Add account:' -ForegroundColor Green
Write-Host "  Tenant:                   $TenantId"
Write-Host "  Application (client) ID:  $($app.appId)"
if ($ReadOnly) { Write-Host '  Read only:                yes (tick it when adding the account)' }
if ($thumbprint) { Write-Host "  Certificate thumbprint:   $thumbprint" }
Write-Host 'A new app may take a few minutes before its first sign-in works.'
