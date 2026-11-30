BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'Clarity.GraphSetup.psm1') -Force
    $script:tenant = [guid]'11111111-0000-0000-0000-000000000001'
    $script:operator = [guid]'11111111-0000-0000-0000-000000000002'
    $script:collector = [guid]'11111111-0000-0000-0000-000000000003'
    $script:clientObject = '11111111-0000-0000-0000-000000000004'
    $script:graphObject = '11111111-0000-0000-0000-000000000005'
    $script:organizationRole = '11111111-0000-0000-0000-000000000006'
    $script:userRole = '11111111-0000-0000-0000-000000000007'
    $script:otherRole = '11111111-0000-0000-0000-000000000008'
    $script:roles = @(
        @{ value = 'Organization.Read.All'; id = $organizationRole; isEnabled = $true; allowedMemberTypes = @('Application') }
        @{ value = 'User.Read.All'; id = $userRole; isEnabled = $true; allowedMemberTypes = @('Application') }
    )
    $script:graph = @{ id = $graphObject; appId = '00000003-0000-0000-c000-000000000000'; appRoles = $roles }
    $script:client = @{ id = $clientObject; appId = $collector.ToString(); appOwnerOrganizationId = $operator.ToString()
        accountEnabled = $true; servicePrincipalType = 'Application' }
    $script:selected = @('Organization.Read.All', 'User.Read.All')
}

Describe 'Shared Graph collector setup' {
    BeforeEach {
        Mock Connect-ClarityGraph -ModuleName Clarity.GraphSetup {}
        Mock Get-ClarityCertificate -ModuleName Clarity.GraphSetup {
            [pscustomobject]@{ Key = 'cHVibGlj'; Start = '2026-01-01T00:00:00Z'; End = '2027-01-01T00:00:00Z'; Thumbprint = 'SYNTHETIC' }
        }
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup {
            if ($Method -eq 'GET' -and $Uri -like '*appRoleAssignments*') {
                return [pscustomobject]@{ value = @(@{ resourceId = $graphObject; appRoleId = $organizationRole }
                        @{ resourceId = $graphObject; appRoleId = $otherRole }) }
            }
            if ($Method -eq 'GET' -and $Uri -like '*00000003-0000-0000-c000-000000000000*') {
                return [pscustomobject]@{ value = @($graph) }
            }
            if ($Method -eq 'GET') { return [pscustomobject]@{ value = @($client) } }
            if ($Uri -like '*/applications') {
                return [pscustomobject]@{ id = $clientObject; appId = $collector.ToString() }
            }
            if ($Uri -like '*/servicePrincipals') { return [pscustomobject]$client }
            return [pscustomobject]@{ id = 'synthetic-assignment' }
        }
    }

    It 'previews selected roles and warns about additional existing grants without writing' {
        $result = Set-ClarityClientAccess -TenantId $tenant -OperatorTenantId $operator -CollectorClientId $collector -GraphRoles $selected
        $result.Mode | Should -Be 'Preview'
        $result.MissingRoles | Should -Be @('User.Read.All')
        $result.AdditionalGraphGrants | Should -Be 1
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter { $Method -eq 'POST' }
    }

    It 'assigns only missing selected roles on the existing verified collector principal' {
        $result = Set-ClarityClientAccess -TenantId $tenant -OperatorTenantId $operator -CollectorClientId $collector -GraphRoles $selected -Apply
        $result.AddedRoles | Should -Be @('User.Read.All')
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Uri -eq "https://graph.microsoft.com/v1.0/servicePrincipals/$graphObject/appRoleAssignedTo" -and
            $Body.principalId -eq $clientObject -and $Body.resourceId -eq $graphObject -and $Body.appRoleId -eq $userRole
        }
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 1 -Exactly -ParameterFilter { $Method -eq 'POST' }
    }

    It 'does not repeat a role assignment when every selected grant already exists' {
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup {
            if ($Method -eq 'GET' -and $Uri -like '*appRoleAssignments*') {
                return [pscustomobject]@{ value = @(@{ resourceId = $graphObject; appRoleId = $organizationRole }
                        @{ resourceId = $graphObject; appRoleId = $userRole }) }
            }
            if ($Uri -like '*00000003-0000-0000-c000-000000000000*') { return [pscustomobject]@{ value = @($graph) } }
            return [pscustomobject]@{ value = @($client) }
        }
        $result = Set-ClarityClientAccess -TenantId $tenant -OperatorTenantId $operator -CollectorClientId $collector -GraphRoles $selected -Apply
        $result.AddedRoles | Should -BeNullOrEmpty
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter { $Method -eq 'POST' }
    }

    It 'creates only the local service principal before granting the selected application roles' {
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup {
            if ($Method -eq 'GET' -and $Uri -like '*00000003-0000-0000-c000-000000000000*') {
                return [pscustomobject]@{ value = @($graph) }
            }
            if ($Method -eq 'GET') { return [pscustomobject]@{ value = @() } }
            if ($Uri -like '*/servicePrincipals') { return [pscustomobject]$client }
            return [pscustomobject]@{ id = 'synthetic-assignment' }
        }
        $result = Set-ClarityClientAccess -TenantId $tenant -OperatorTenantId $operator -CollectorClientId $collector -GraphRoles $selected -Apply
        $result.AddedRoles.Count | Should -Be 2
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Uri -eq 'https://graph.microsoft.com/v1.0/servicePrincipals' -and $Body.appId -eq $collector.ToString()
        }
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 2 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Uri -like '*/appRoleAssignedTo'
        }
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Uri -like '*/applications'
        }
    }

    It 'rejects unsupported, duplicate or missing baseline roles before connecting' {
        foreach ($invalid in @(@('User.Read.All'), @('Organization.Read.All', 'Directory.ReadWrite.All'),
                @('Organization.Read.All', 'Organization.Read.All'))) {
            { Set-ClarityClientAccess -TenantId $tenant -OperatorTenantId $operator -CollectorClientId $collector -GraphRoles $invalid } |
                Should -Throw '*distinct supported*'
        }
        Should -Invoke Connect-ClarityGraph -ModuleName Clarity.GraphSetup -Times 0 -Exactly
    }

    It 'refuses grants when the existing service principal belongs to another operator' {
        $foreign = $client.Clone()
        $foreign.appOwnerOrganizationId = '11111111-0000-0000-0000-000000000099'
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup {
            if ($Uri -like '*00000003-0000-0000-c000-000000000000*') { return [pscustomobject]@{ value = @($graph) } }
            return [pscustomobject]@{ value = @($foreign) }
        }
        { Set-ClarityClientAccess -TenantId $tenant -OperatorTenantId $operator -CollectorClientId $collector -GraphRoles $selected -Apply } |
            Should -Throw '*expected operator*'
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter { $Method -eq 'POST' }
    }

    It 'previews an operator registration without creating it' {
        $receipt = Join-Path $TestDrive 'preview.json'
        $result = Initialize-ClarityCollector -OperatorTenantId $operator -VaultName 'syntheticvault' -CertificateName 'collector' `
            -DisplayName 'Synthetic collector' -ReceiptPath $receipt
        $result.Mode | Should -Be 'Preview'
        Test-Path -LiteralPath $receipt | Should -BeFalse
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter { $Method -eq 'POST' }
    }

    It 'creates one multitenant registration with only the public certificate and a non-overwriting receipt' {
        $receipt = Join-Path $TestDrive 'created.json'
        $result = Initialize-ClarityCollector -OperatorTenantId $operator -VaultName 'syntheticvault' -CertificateName 'collector' `
            -DisplayName 'Synthetic collector' -ReceiptPath $receipt -Apply
        $result.Mode | Should -Be 'Created'
        (Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json).clientId | Should -Be $collector.ToString()
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 1 -Exactly -ParameterFilter {
            $Method -eq 'POST' -and $Uri -eq 'https://graph.microsoft.com/v1.0/applications' -and
            $Body.signInAudience -eq 'AzureADMultipleOrgs' -and $Body.keyCredentials[0].key -eq 'cHVibGlj' -and
            -not $Body.ContainsKey('passwordCredentials') -and -not $Body.ContainsKey('requiredResourceAccess')
        }
        { Initialize-ClarityCollector -OperatorTenantId $operator -VaultName 'syntheticvault' -CertificateName 'collector' `
                -DisplayName 'Synthetic collector' -ReceiptPath $receipt -Apply } | Should -Throw '*receipt already exists*'
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 1 -Exactly -ParameterFilter { $Method -eq 'POST' }
    }

    It 'retains a pending receipt when registration outcome is uncertain' {
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup { throw 'Synthetic Graph failure' }
        $receipt = Join-Path $TestDrive 'pending.json'
        { Initialize-ClarityCollector -OperatorTenantId $operator -VaultName 'syntheticvault' -CertificateName 'collector' `
                -DisplayName 'Synthetic collector' -ReceiptPath $receipt -Apply } | Should -Throw
        (Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json).status | Should -Be 'Pending'
        { Initialize-ClarityCollector -OperatorTenantId $operator -VaultName 'syntheticvault' -CertificateName 'collector' `
                -DisplayName 'Synthetic collector' -ReceiptPath $receipt -Apply } | Should -Throw '*receipt already exists*'
    }
}

Describe 'Graph request address validation' {
    It 'rejects unsafe Graph continuation hosts' {
        InModuleScope Clarity.GraphSetup {
            { Invoke-ClarityGraph -Method GET -Uri 'https://other.example.test/v1.0/servicePrincipals' } | Should -Throw '*unsafe*'
        }
    }
}

Describe 'Graph pagination' {
    It 'follows a continuation after an empty page and accepts a final page without a continuation property' {
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup {
            if ($Uri -like '*page=2') { return [pscustomobject]@{ value = @(@{ id = 'synthetic' }) } }
            return [pscustomobject]@{ value = @(); '@odata.nextLink' = 'https://graph.microsoft.com/v1.0/example?page=2' }
        }
        $items = @(InModuleScope Clarity.GraphSetup { Get-ClarityGraphCollection 'https://graph.microsoft.com/v1.0/example' })
        $items.Count | Should -Be 1
        $items[0].id | Should -Be 'synthetic'
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 2 -Exactly
    }

    It 'also follows a hashtable continuation' {
        Mock Invoke-ClarityGraph -ModuleName Clarity.GraphSetup {
            if ($Uri -like '*page=2') { return @{ value = @(@{ id = 'synthetic' }) } }
            return @{ value = @(); '@odata.nextLink' = 'https://graph.microsoft.com/v1.0/example?page=2' }
        }
        $items = @(InModuleScope Clarity.GraphSetup { Get-ClarityGraphCollection 'https://graph.microsoft.com/v1.0/example' })
        $items.Count | Should -Be 1
        $items[0].id | Should -Be 'synthetic'
        Should -Invoke Invoke-ClarityGraph -ModuleName Clarity.GraphSetup -Times 2 -Exactly
    }
}

Describe 'Public Key Vault certificate validation' {
    BeforeAll {
        function global:az { param([Parameter(ValueFromRemainingArguments)][string[]]$Arguments) throw 'Unexpected Azure CLI call.' }
        $rsa = [System.Security.Cryptography.RSA]::Create(2048)
        $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=synthetic.example.test', $rsa, [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddDays(-1), [DateTimeOffset]::UtcNow.AddDays(1))
        $script:publicCertificate = [Convert]::ToBase64String($cert.RawData)
        $cert.Dispose()
        $rsa.Dispose()
        $script:certificateJson = @{
            attributes = @{ enabled = $true }
            policy = @{ keyProperties = @{ exportable = $true }; secretProperties = @{ contentType = 'application/x-pkcs12' } }
            cer = $publicCertificate
        } | ConvertTo-Json -Depth 5
    }

    AfterAll { Remove-Item Function:\az -ErrorAction SilentlyContinue }

    It 'reads and validates only public RSA certificate metadata from the operator tenant' {
        Mock az -ModuleName Clarity.GraphSetup {
            $global:LASTEXITCODE = 0
            switch ($Arguments[0]) {
                'cloud' { return 'AzureCloud' }
                'account' { return $operator.ToString() }
                'keyvault' { return $certificateJson }
            }
        }
        $result = InModuleScope Clarity.GraphSetup -Parameters @{ Id = $operator } {
            Get-ClarityCertificate -TenantId $Id -VaultName 'syntheticvault' -CertificateName 'collector'
        }
        $result.Key | Should -Be $publicCertificate
        $result.Thumbprint | Should -Not -BeNullOrEmpty
        Should -Invoke az -ModuleName Clarity.GraphSetup -Times 1 -Exactly -ParameterFilter {
            $Arguments[0] -eq 'keyvault' -and $Arguments[1] -eq 'certificate' -and $Arguments[2] -eq 'show'
        }
        Should -Invoke az -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter { $Arguments[1] -eq 'secret' }
    }

    It 'rejects an Azure CLI session in another tenant before reading a certificate' {
        Mock az -ModuleName Clarity.GraphSetup {
            $global:LASTEXITCODE = 0
            if ($Arguments[0] -eq 'cloud') { return 'AzureCloud' }
            return '11111111-0000-0000-0000-000000000099'
        }
        InModuleScope Clarity.GraphSetup -Parameters @{ Id = $operator } {
            { Get-ClarityCertificate -TenantId $Id -VaultName 'syntheticvault' -CertificateName 'collector' } |
                Should -Throw '*does not match*'
        }
        Should -Invoke az -ModuleName Clarity.GraphSetup -Times 0 -Exactly -ParameterFilter { $Arguments[0] -eq 'keyvault' }
    }
}
