# Clarity enterprise principal recreation, version 1.0.0.
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)]
    [ValidateScript({ $_ -ne [guid]::Empty })]
    [guid] $TargetTenantId,

    [Parameter(Mandatory)]
    [ValidateScript({ $_ -ne [guid]::Empty })]
    [guid] $ApplicationId
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Review the publisher, multitenant availability and target before executing.
# This script does not configure SSO, credentials, permissions, consent or assignments.
$tenant = az account show --query tenantId --output tsv
if ($LASTEXITCODE -ne 0) { throw 'Azure CLI could not read the active account.' }
$actualTenant = [guid]::Empty
if (-not [guid]::TryParse(($tenant | Out-String).Trim(), [ref] $actualTenant) -or $actualTenant -ne $TargetTenantId) {
    throw 'The active Azure CLI tenant does not match the selected target.'
}

$json = az ad sp list --all --filter "appId eq '$ApplicationId'" --query '[].{id:id,appId:appId}' --output json
if ($LASTEXITCODE -ne 0) { throw 'Azure CLI could not check existing service principals.' }
try {
    $text = ($json | Out-String).Trim()
    if ([string]::IsNullOrWhiteSpace($text)) { throw 'Empty response.' }
    $principals = ConvertFrom-Json -InputObject $text -NoEnumerate
    if ($principals -isnot [array]) { throw 'Expected an array.' }
}
catch {
    throw 'Azure CLI returned an invalid service principal list.'
}
if ($principals.Count -gt 1) { throw 'Multiple service principals matched the application ID. Review manually.' }
if ($principals.Count -eq 1) {
    $existingId = [guid]::Empty
    $existingAppId = [guid]::Empty
    if (-not [guid]::TryParse([string] $principals[0].id, [ref] $existingId) -or $existingId -eq [guid]::Empty `
        -or -not [guid]::TryParse([string] $principals[0].appId, [ref] $existingAppId) -or $existingAppId -ne $ApplicationId) {
        throw 'The existing service principal could not be verified.'
    }
    Write-Output "An existing service principal was found: $existingId. No change was made."
    return
}

if ($PSCmdlet.ShouldProcess("application $ApplicationId in tenant $TargetTenantId", 'Create a service principal')) {
    $created = az ad sp create --id $ApplicationId --query '{id:id,appId:appId}' --output json
    if ($LASTEXITCODE -ne 0) { throw 'Azure CLI could not create the service principal. Review the error before retrying.' }
    try {
        $result = $created | ConvertFrom-Json
        $createdId = [guid]::Empty
        $createdAppId = [guid]::Empty
        if (-not [guid]::TryParse([string] $result.id, [ref] $createdId) -or $createdId -eq [guid]::Empty `
            -or -not [guid]::TryParse([string] $result.appId, [ref] $createdAppId) -or $createdAppId -ne $ApplicationId) {
            throw 'Unexpected result.'
        }
    }
    catch {
        throw 'The creation result could not be verified. Check the target tenant before retrying.'
    }
    Write-Output "Service principal created: $createdId. Configuration and verification remain manual."
}
