Set-StrictMode -Version 2

$script:GraphRoot = 'https://graph.microsoft.com/v1.0'
$script:GraphAppId = [guid]'00000003-0000-0000-c000-000000000000'
$script:SupportedRoles = @(
    'Organization.Read.All', 'User.Read.All', 'Group.Read.All', 'Member.Read.Hidden',
    'Directory.Read.All', 'Device.Read.All', 'Domain.Read.All', 'LicenseAssignment.Read.All',
    'Application.Read.All', 'DeviceManagementApps.Read.All', 'DeviceManagementServiceConfig.Read.All',
    'DeviceManagementManagedDevices.Read.All', 'DeviceManagementConfiguration.Read.All',
    'Sites.Read.All', 'Files.Read.All', 'Reports.Read.All', 'Team.ReadBasic.All',
    'Channel.ReadBasic.All', 'TeamMember.Read.All'
)

function Connect-ClarityGraph {
    param([guid]$TenantId, [string[]]$Scopes)
    if (-not (Get-Module -ListAvailable -Name Microsoft.Graph.Authentication)) {
        throw 'Microsoft.Graph.Authentication is required. Install it separately before running this script.'
    }
    Import-Module Microsoft.Graph.Authentication -ErrorAction Stop
    Connect-MgGraph -TenantId $TenantId.ToString() -Scopes $Scopes -ContextScope Process -NoWelcome -ErrorAction Stop | Out-Null
    $context = Get-MgContext
    if ($null -eq $context -or $context.AuthType -ne 'Delegated' -or
        $context.TenantId -ne $TenantId.ToString() -or $context.Environment -ne 'Global') {
        throw 'The Microsoft Graph session must use delegated access in the requested public-cloud tenant.'
    }
}

function Invoke-ClarityGraph {
    param([string]$Method, [string]$Uri, [object]$Body)
    $address = [uri]$Uri
    if (-not $address.IsAbsoluteUri -or $address.Scheme -ne 'https' -or
        $address.Host -ne 'graph.microsoft.com' -or -not $address.IsDefaultPort -or
        $address.UserInfo -or $address.Fragment -or -not $address.AbsolutePath.StartsWith('/v1.0/')) {
        throw 'Microsoft Graph returned an unsafe request address.'
    }
    $parameters = @{ Method = $Method; Uri = $address.AbsoluteUri; OutputType = 'PSObject'; ErrorAction = 'Stop' }
    if ($null -ne $Body) {
        $parameters.Body = $Body | ConvertTo-Json -Depth 12 -Compress
        $parameters.ContentType = 'application/json'
    }
    try {
        Invoke-MgGraphRequest @parameters
    }
    catch {
        throw "Microsoft Graph $Method failed. Check the tenant, delegated permissions and administrator role before retrying."
    }
}

function Get-ClarityGraphCollection {
    param([string]$Uri)
    $next = $Uri
    for ($page = 0; $next; $page++) {
        if ($page -ge 100) { throw 'Microsoft Graph returned too many pages; no changes were made.' }
        $result = Invoke-ClarityGraph -Method GET -Uri $next
        if ($null -eq $result -or $null -eq $result.value) { throw 'Microsoft Graph returned an incomplete collection.' }
        foreach ($item in $result.value) { $item }
        if ($result -is [System.Collections.IDictionary]) {
            $next = $result['@odata.nextLink']
        }
        else {
            $nextProperty = $result.PSObject.Properties['@odata.nextLink']
            $next = if ($null -ne $nextProperty) { $nextProperty.Value } else { $null }
        }
    }
}

function Test-ClarityGuid {
    param([object]$Value)
    $parsed = [guid]::Empty
    [guid]::TryParse([string]$Value, [ref]$parsed) -and $parsed -ne [guid]::Empty
}

function Get-ClarityCertificate {
    param([guid]$TenantId, [string]$VaultName, [string]$CertificateName)
    if (-not (Get-Command az -ErrorAction SilentlyContinue)) { throw 'Azure CLI is required to read the public Key Vault certificate.' }
    $cloud = az cloud show --query name --output tsv
    if ($LASTEXITCODE -ne 0 -or $cloud -ne 'AzureCloud') { throw 'Sign in to the Azure public cloud before reading the certificate.' }
    $tenant = az account show --query tenantId --output tsv
    if ($LASTEXITCODE -ne 0 -or $tenant -ne $TenantId.ToString()) { throw 'The Azure CLI tenant does not match the operator tenant.' }
    $certificateJson = az keyvault certificate show --vault-name $VaultName --name $CertificateName --output json
    if ($LASTEXITCODE -ne 0) { throw 'The Key Vault certificate could not be read. No registration was created.' }
    $certificate = $certificateJson | ConvertFrom-Json
    if (-not $certificate.attributes.enabled -or -not $certificate.policy.keyProperties.exportable -or
        $certificate.policy.secretProperties.contentType -ne 'application/x-pkcs12' -or -not $certificate.cer) {
        throw 'The certificate must be enabled and exportable as PKCS#12 in Key Vault.'
    }
    $bytes = [Convert]::FromBase64String($certificate.cer)
    $publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($bytes)
    if ($publicCertificate.PublicKey.Oid.Value -ne '1.2.840.113549.1.1.1' -or
        $publicCertificate.NotBefore.ToUniversalTime() -gt [datetime]::UtcNow -or
        $publicCertificate.NotAfter.ToUniversalTime() -le [datetime]::UtcNow) {
        throw 'The certificate must contain a currently valid RSA public key.'
    }
    [pscustomobject]@{
        Key = [Convert]::ToBase64String($publicCertificate.RawData)
        Start = $publicCertificate.NotBefore.ToUniversalTime().ToString('o')
        End = $publicCertificate.NotAfter.ToUniversalTime().ToString('o')
        Thumbprint = $publicCertificate.Thumbprint
    }
}

function Initialize-ClarityCollector {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][guid]$OperatorTenantId,
        [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9-]{3,24}$')][string]$VaultName,
        [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9-]{1,127}$')][string]$CertificateName,
        [Parameter(Mandatory)][ValidateLength(1,120)][string]$DisplayName,
        [Parameter(Mandatory)][string]$ReceiptPath,
        [switch]$Apply
    )
    if ($OperatorTenantId -eq [guid]::Empty -or [string]::IsNullOrWhiteSpace($DisplayName)) {
        throw 'A nonempty operator tenant and collector display name are required.'
    }
    $receipt = [IO.Path]::GetFullPath($ReceiptPath)
    if (Test-Path -LiteralPath $receipt) {
        throw 'The registration receipt already exists. Review it and the operator tenant before attempting another registration.'
    }
    $certificate = Get-ClarityCertificate -TenantId $OperatorTenantId -VaultName $VaultName -CertificateName $CertificateName
    Connect-ClarityGraph -TenantId $OperatorTenantId -Scopes @('AppRegistration.Create')
    $body = @{
        displayName = $DisplayName
        signInAudience = 'AzureADMultipleOrgs'
        keyCredentials = @(@{
            displayName = 'Clarity collector certificate'
            type = 'AsymmetricX509Cert'
            usage = 'Verify'
            key = $certificate.Key
            startDateTime = $certificate.Start
            endDateTime = $certificate.End
        })
    }
    if (-not $Apply) {
        return [pscustomobject]@{ Mode = 'Preview'; OperatorTenantId = $OperatorTenantId; VaultName = $VaultName
            CertificateName = $CertificateName; Thumbprint = $certificate.Thumbprint; ReceiptPath = $receipt }
    }

    $stream = [IO.File]::Open($receipt, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::Read)
    $writer = [IO.StreamWriter]::new($stream, [Text.UTF8Encoding]::new($false), 1024, $true)
    try {
        $writer.Write((@{ status = 'Pending'; operatorTenantId = $OperatorTenantId.ToString() } | ConvertTo-Json -Compress))
        $writer.Flush()
        $created = Invoke-ClarityGraph -Method POST -Uri "$script:GraphRoot/applications" -Body $body
        if (-not (Test-ClarityGuid $created.id) -or -not (Test-ClarityGuid $created.appId)) {
            throw 'The registration response is incomplete. Keep the pending receipt and reconcile the operator tenant before retrying.'
        }
        $stream.SetLength(0)
        $stream.Position = 0
        $writer.Write((@{ status = 'Created'; operatorTenantId = $OperatorTenantId.ToString(); objectId = $created.id
                clientId = $created.appId; vaultName = $VaultName; certificateName = $CertificateName
                certificateThumbprint = $certificate.Thumbprint } | ConvertTo-Json -Compress))
        $writer.Flush()
        [pscustomobject]@{ Mode = 'Created'; OperatorTenantId = $OperatorTenantId; ClientId = $created.appId
            ObjectId = $created.id; ReceiptPath = $receipt }
    }
    finally {
        $writer.Dispose()
        $stream.Dispose()
    }
}

function Set-ClarityClientAccess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][guid]$TenantId,
        [Parameter(Mandatory)][guid]$OperatorTenantId,
        [Parameter(Mandatory)][guid]$CollectorClientId,
        [Parameter(Mandatory)][string[]]$GraphRoles,
        [switch]$Apply
    )
    if ($TenantId -eq [guid]::Empty -or $OperatorTenantId -eq [guid]::Empty -or
        $CollectorClientId -eq [guid]::Empty -or $CollectorClientId -eq $script:GraphAppId) {
        throw 'Nonempty tenant and collector application IDs are required.'
    }
    $roles = @($GraphRoles | Sort-Object -Unique)
    if ($roles.Count -ne $GraphRoles.Count -or 'Organization.Read.All' -notin $roles -or
        @($roles | Where-Object { $_ -cnotin $script:SupportedRoles }).Count -gt 0) {
        throw 'Select distinct supported Graph application roles and include Organization.Read.All.'
    }
    Connect-ClarityGraph -TenantId $TenantId -Scopes @('Application.ReadWrite.All', 'AppRoleAssignment.ReadWrite.All')
    $graphFilter = [uri]::EscapeDataString("appId eq '$script:GraphAppId'")
    $clientFilter = [uri]::EscapeDataString("appId eq '$CollectorClientId'")
    $resources = @(Get-ClarityGraphCollection "$script:GraphRoot/servicePrincipals?`$filter=$graphFilter&`$select=id,appId,appRoles")
    $clients = @(Get-ClarityGraphCollection "$script:GraphRoot/servicePrincipals?`$filter=$clientFilter&`$select=id,appId,appOwnerOrganizationId,accountEnabled,servicePrincipalType")
    if ($resources.Count -ne 1 -or $resources[0].appId -ne $script:GraphAppId.ToString() -or
        -not (Test-ClarityGuid $resources[0].id) -or $clients.Count -gt 1) {
        throw 'The Microsoft Graph or collector service principal could not be uniquely identified.'
    }
    $resource = $resources[0]
    $selected = foreach ($name in $roles) {
        $matches = @($resource.appRoles | Where-Object {
            $_.value -ceq $name -and $_.isEnabled -eq $true -and 'Application' -in $_.allowedMemberTypes
        })
        if ($matches.Count -ne 1 -or -not (Test-ClarityGuid $matches[0].id)) {
            throw "The selected application role $name is not available in Microsoft Graph."
        }
        [pscustomobject]@{ Name = $name; Id = $matches[0].id }
    }
    $client = if ($clients.Count -eq 1) { $clients[0] } else { $null }
    if ($null -ne $client -and ($client.appId -ne $CollectorClientId.ToString() -or
        $client.appOwnerOrganizationId -ne $OperatorTenantId.ToString() -or
        $client.servicePrincipalType -ne 'Application' -or $client.accountEnabled -ne $true -or -not (Test-ClarityGuid $client.id))) {
        throw 'The collector service principal does not match the expected operator or is disabled.'
    }
    $assignments = if ($null -ne $client) {
        @(Get-ClarityGraphCollection "$script:GraphRoot/servicePrincipals/$($client.id)/appRoleAssignments?`$select=id,appRoleId,resourceId")
    } else { @() }
    $existing = @($assignments | Where-Object { $_.resourceId -eq $resource.id })
    $selectedIds = @($selected | ForEach-Object { $_.Id })
    $existingIds = @($existing | ForEach-Object { $_.appRoleId })
    $additional = @($existing | Where-Object { $_.appRoleId -notin $selectedIds }).Count
    if ($additional -gt 0) {
        Write-Warning "$additional other Microsoft Graph application grants already exist and will not be removed."
    }
    $missing = @($selected | Where-Object { $_.Id -notin $existingIds })
    if (-not $Apply) {
        return [pscustomobject]@{ Mode = 'Preview'; TenantId = $TenantId; CollectorClientId = $CollectorClientId
            CreateServicePrincipal = ($null -eq $client); SelectedRoles = $roles; MissingRoles = @($missing | ForEach-Object { $_.Name })
            AdditionalGraphGrants = $additional }
    }
    if ($null -eq $client) {
        $client = Invoke-ClarityGraph -Method POST -Uri "$script:GraphRoot/servicePrincipals" -Body @{ appId = $CollectorClientId.ToString() }
        if ($client.appId -ne $CollectorClientId.ToString() -or $client.appOwnerOrganizationId -ne $OperatorTenantId.ToString() -or
            $client.servicePrincipalType -ne 'Application' -or $client.accountEnabled -ne $true -or -not (Test-ClarityGuid $client.id)) {
            throw 'The created service principal does not match the expected operator. No Graph roles were granted; review it in the tenant.'
        }
    }
    foreach ($role in $missing) {
        $assignment = @{ principalId = $client.id; resourceId = $resource.id; appRoleId = $role.Id }
        Invoke-ClarityGraph -Method POST -Uri "$script:GraphRoot/servicePrincipals/$($resource.id)/appRoleAssignedTo" -Body $assignment | Out-Null
    }
    [pscustomobject]@{ Mode = 'Applied'; TenantId = $TenantId; CollectorClientId = $CollectorClientId
        SelectedRoles = $roles; AddedRoles = @($missing | ForEach-Object { $_.Name }); AdditionalGraphGrants = $additional }
}

Export-ModuleMember -Function Initialize-ClarityCollector, Set-ClarityClientAccess
