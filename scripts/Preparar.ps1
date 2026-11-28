$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
# ================ Aqui se genera configuracion local sin incluir secretos en el codigo ================
function New-Secret([int]$Bytes = 24) {
    $buffer = New-Object byte[] $Bytes
    $generator = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $generator.GetBytes($buffer) } finally { $generator.Dispose() }
    [BitConverter]::ToString($buffer).Replace('-', '').ToLowerInvariant()
}
if (-not (Test-Path -LiteralPath '.env')) {
    @("POSTGRES_PASSWORD=$(New-Secret)", 'POSTGRES_PORT=55432', 'APP_PORT=5080') |
        Set-Content -LiteralPath '.env' -Encoding ascii
    Write-Host '.env creado. No lo suba al repositorio ni al ZIP.'
} else { Write-Host '.env ya existe; configuracion conservada.' }

# Claves API por rol (laboratorio de gestion de errores). Se agregan solo si faltan.
$lines = @(Get-Content -LiteralPath '.env')
$added = $false
foreach ($pair in @(@('API_KEY_ADMIN', 'adm'), @('API_KEY_OPERADOR', 'ope'), @('API_KEY_AUDITOR', 'aud'))) {
    if (-not ($lines | Where-Object { $_ -match "^$($pair[0])=" })) {
        $lines += "$($pair[0])=$($pair[1])-$(New-Secret 12)"
        $added = $true
    }
}
if ($added) {
    $lines | Set-Content -LiteralPath '.env' -Encoding ascii
    Write-Host 'Claves API agregadas a .env.'
}
Write-Host 'Claves API para la interfaz web y las pruebas (Administrador, Operador, Auditor):'
$lines | Where-Object { $_ -match '^API_KEY_' } | ForEach-Object { Write-Host "  $_" }
