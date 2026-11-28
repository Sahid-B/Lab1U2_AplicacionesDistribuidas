# Genera el ZIP de entrega del laboratorio sin dependencias descargables, compilaciones,
# carpetas temporales ni credenciales (.env).
param([string]$Nombre = 'Proyecto_LabErrores_BosquezFelixRommelSahid.zip')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ('banking-entrega-' + [Guid]::NewGuid().ToString('N'))
$content = Join-Path $staging 'BankingU2'
New-Item -ItemType Directory -Path $content | Out-Null
try {
    robocopy $root $content /E /XD bin obj .vs .git informe TestResults /XF .env *.zip *.log *.user /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'No se pudieron copiar los archivos del proyecto' }
    if (Test-Path -LiteralPath (Join-Path $content '.env')) { throw '.env no debe incluirse en la entrega' }
    $destination = Join-Path $root $Nombre
    if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination }
    Compress-Archive -Path $content -DestinationPath $destination
    $size = [math]::Round((Get-Item -LiteralPath $destination).Length / 1MB, 2)
    Write-Host "ZIP generado: $destination ($size MB). Limite del aula: 20 MB."
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
