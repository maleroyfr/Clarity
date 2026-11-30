[CmdletBinding()]
param(
    [Parameter(Mandatory)][guid]$OperatorTenantId,
    [Parameter(Mandatory)][string]$VaultName,
    [Parameter(Mandatory)][string]$CertificateName,
    [Parameter(Mandatory)][string]$DisplayName,
    [Parameter(Mandatory)][string]$ReceiptPath,
    [switch]$Apply
)

Import-Module (Join-Path $PSScriptRoot 'Clarity.GraphSetup.psm1') -Force -ErrorAction Stop
Initialize-ClarityCollector @PSBoundParameters
