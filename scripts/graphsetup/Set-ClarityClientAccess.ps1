[CmdletBinding()]
param(
    [Parameter(Mandatory)][guid]$TenantId,
    [Parameter(Mandatory)][guid]$OperatorTenantId,
    [Parameter(Mandatory)][guid]$CollectorClientId,
    [Parameter(Mandatory)][string[]]$GraphRoles,
    [switch]$Apply
)

Import-Module (Join-Path $PSScriptRoot 'Clarity.GraphSetup.psm1') -Force -ErrorAction Stop
Set-ClarityClientAccess @PSBoundParameters
