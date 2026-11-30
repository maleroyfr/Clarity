# Shared Graph collector setup 1.0.0

This kit prepares the **single operator-owned multitenant collector application**.
It is separate from application recreation. It does not configure Clarity, execute
a collection, create a customer-owned app registration, or grant consent to the
interactive sign-in app. Both scripts preview by default. Review the values and
output, then rerun the same command with `-Apply` only after authorization.
Signing in can itself require consent to the delegated Graph PowerShell setup
scopes, including during preview.

## Prerequisites

- PowerShell 7, Azure CLI signed in to the operator tenant, and
  `Microsoft.Graph.Authentication` for delegated Microsoft Graph access.
  The kit uses the public Azure and Graph clouds only.
- An existing, enabled, current RSA certificate in Key Vault whose policy permits
  export as PKCS#12. Only its public certificate is read by this kit. Clarity's
  managed identity separately needs read access to the certificate and backing
  secret. Provisioning, credential rotation and access-policy changes are not
  performed here.
- An operator allowed to create an application using the delegated
  `AppRegistration.Create` Graph scope, and an administrator in each client
  tenant allowed to create its service principal and assign the selected
  application permissions. Client setup signs in with delegated
  `Application.ReadWrite.All` and `AppRoleAssignment.ReadWrite.All`, which are
  powerful administrative rights for this setup session, not collector rights.
- Review the actual section permissions in `docs/connectors/microsoft-graph.md`
  and the other selected producer catalogs. Include `Organization.Read.All`
  for tenant verification and only the extra roles needed by chosen sections.

## 1. Operator tenant, once

Extract the ZIP and run the following from the extracted directory, replacing
every placeholder. This first invocation checks the certificate and previews.

```powershell
.\graphsetup\Initialize-ClarityCollector.ps1 -OperatorTenantId 'OPERATOR_TENANT_GUID' -VaultName 'VAULT_NAME' -CertificateName 'CERTIFICATE_NAME' -DisplayName 'Clarity collector' -ReceiptPath '.\collector-receipt.json'
```

After review, rerun with `-Apply`. A new multitenant app registration is created
with the certificate's public key and no client secret. The receipt contains its
application ID and public configuration, not a credential. It is created before
the Graph write and is never overwritten. If its status remains `Pending`, the
write outcome is uncertain: inspect the operator tenant before any retry and
keep the receipt. Configure the resulting app ID and existing vault certificate
in the server's `GraphCollector` settings.

## 2. Each client tenant

Verify the operator tenant ID and app ID independently against the operator
receipt. The following preview selects the minimum tenant-verification role
only; add the specific application role names needed by the selected sections.

```powershell
.\graphsetup\Set-ClarityClientAccess.ps1 -TenantId 'CLIENT_TENANT_GUID' -OperatorTenantId 'OPERATOR_TENANT_GUID' -CollectorClientId 'COLLECTOR_APP_GUID' -GraphRoles 'Organization.Read.All'
```

After review, rerun with `-Apply`. The script creates only the target-local
service principal if absent, checks its owning tenant and enabled state, then
creates only missing, selected Graph app-role assignments. It does not add
permissions to the shared app declaration or run blanket admin consent.
Existing extra grants are counted and retained, not silently revoked. If the
principal must be created, its owner can be checked only after creation; an
unexpected owner stops all grants and leaves that principal for administrator
review. A failed operation may have created the principal or some assignments;
inspect the tenant and rerun after resolving the error. Existing assignments are
recognized on retry. Revocation is a separate manual administrative decision.

## Boundaries and verification

The kit uses Graph v1.0 `GET /servicePrincipals`,
`GET /servicePrincipals/{id}/appRoleAssignments`, `POST /applications`,
`POST /servicePrincipals`, and `POST /servicePrincipals/{graph-id}/appRoleAssignedTo`.
It reads public certificate metadata through `az keyvault certificate show`.
It does not download the private certificate or any token, reset credentials,
remove grants or use `az ad app permission admin-consent`.

The tests use PowerShell 7 and Pester 5.7.1 with synthetic Graph responses.
No real tenant, live Microsoft Graph SDK version, Key Vault or Azure CLI version
has been certified. Perform a controlled operator pilot before production use.
