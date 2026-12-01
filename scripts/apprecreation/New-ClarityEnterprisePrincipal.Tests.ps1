BeforeAll {
    $script:path = Join-Path $PSScriptRoot 'New-ClarityEnterprisePrincipal.ps1'
    $script:tenant = [guid]'11111111-0000-0000-0000-000000000001'
    $script:app = [guid]'11111111-0000-0000-0000-000000000002'
    $script:object = '11111111-0000-0000-0000-000000000003'
    function global:az { }
}

Describe 'External application service principal script' {
    BeforeEach {
        $global:LASTEXITCODE = 0
        Mock az {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'account') { return $tenant.ToString() }
            if ($args[2] -eq 'list') { return '[]' }
            if ($args[2] -eq 'create') { return "{`"id`":`"$object`",`"appId`":`"$app`"}" }
            throw 'Unexpected command'
        }
    }

    It 'previews without creating and creates only after confirmation' {
        & $path -TargetTenantId $tenant -ApplicationId $app -WhatIf
        Should -Invoke az -Times 0 -Exactly -ParameterFilter { $args[2] -eq 'create' }
        & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false
        Should -Invoke az -Times 1 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }

    It 'never creates in another active tenant' {
        Mock az {
            $global:LASTEXITCODE = 0
            return '11111111-0000-0000-0000-000000000099'
        }
        { & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false } | Should -Throw '*active Azure CLI tenant*'
        Should -Invoke az -Times 0 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }

    It 'reuses a verified existing principal without writing' {
        Mock az {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'account') { return $tenant.ToString() }
            return "[{`"id`":`"$object`",`"appId`":`"$app`"}]"
        }
        & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false | Should -Match 'No change was made'
        Should -Invoke az -Times 0 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }

    It 'fails closed on an invalid or ambiguous result' {
        Mock az {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'account') { return $tenant.ToString() }
            return "[{`"id`":`"$object`",`"appId`":`"$app`"},{`"id`":`"$object`",`"appId`":`"$app`"}]"
        }
        { & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false } | Should -Throw '*Multiple service principals*'
        Should -Invoke az -Times 0 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }

    It 'does not create after a failed lookup' {
        Mock az {
            if ($args[0] -eq 'account') {
                $global:LASTEXITCODE = 0
                return $tenant.ToString()
            }
            $global:LASTEXITCODE = 1
            return ''
        }
        { & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false } | Should -Throw '*could not check*'
        Should -Invoke az -Times 0 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }

    It 'does not create when a successful lookup returns invalid JSON or a non-array' -TestCases @(
        @{ Response = '' },
        @{ Response = 'not-json' },
        @{ Response = 'null' },
        @{ Response = '{}' },
        @{ Response = '""' }
    ) {
        param($Response)
        Mock az {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'account') { return $tenant.ToString() }
            return $Response
        }
        { & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false } | Should -Throw '*invalid service principal list*'
        Should -Invoke az -Times 0 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }

    It 'reports an unverified creation result without retrying' {
        Mock az {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq 'account') { return $tenant.ToString() }
            if ($args[2] -eq 'list') { return '[]' }
            return '{}'
        }
        { & $path -TargetTenantId $tenant -ApplicationId $app -Confirm:$false } | Should -Throw '*could not be verified*'
        Should -Invoke az -Times 1 -Exactly -ParameterFilter { $args[2] -eq 'create' }
    }
}

AfterAll {
    Remove-Item Function:\az -ErrorAction SilentlyContinue
}
