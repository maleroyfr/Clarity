param([uri]$BaseUri = 'http://127.0.0.1:5081')
$ErrorActionPreference = 'Stop'
if ($BaseUri.Scheme -ne 'http' -or $BaseUri.Host -ne '127.0.0.1') {
    throw 'Use the loopback Development preview only.'
}
$headers = @{ 'X-Clarity-Persona' = 'platform-admin' }
$token = Invoke-RestMethod "$($BaseUri.AbsoluteUri.TrimEnd('/'))/api/antiforgery" -Headers $headers -SessionVariable session
$headers['X-CSRF-TOKEN'] = $token.token
Invoke-RestMethod "$($BaseUri.AbsoluteUri.TrimEnd('/'))/development/demo" -Method Post -Headers $headers -WebSession $session -TimeoutSec 600
