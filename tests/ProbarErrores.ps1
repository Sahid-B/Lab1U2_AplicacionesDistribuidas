<#
  Laboratorio: Gestion de errores en servicios.
  Reproduce con solicitudes HTTP reales la matriz de escenarios (400, 401, 403, 404, 409, 429, 500, 502, 503, 504)
  y las pruebas de PostgreSQL (restriccion, ROLLBACK, concurrencia y, con -IncluirBaseDatos, caida de la base).
  Guarda la evidencia en tests/evidencias/ (JSON, CSV y lineas de log relacionadas por requestId).

  Uso:
    powershell -ExecutionPolicy Bypass -File .\tests\ProbarErrores.ps1
    powershell -ExecutionPolicy Bypass -File .\tests\ProbarErrores.ps1 -IncluirBaseDatos   # detiene y reinicia postgres
#>
param(
    [string]$BaseUrl = 'http://localhost:5080',
    [switch]$IncluirBaseDatos
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$root = Split-Path $PSScriptRoot -Parent

# ---------- Configuracion: claves por rol desde .env (nunca escritas en el codigo) ----------
$envValues = @{}
Get-Content -LiteralPath (Join-Path $root '.env') | ForEach-Object {
    if ($_ -match '^\s*([A-Z_]+)\s*=\s*(.*)$') { $envValues[$Matches[1]] = $Matches[2].Trim() }
}
$Keys = @{ Admin = $envValues['API_KEY_ADMIN']; Operador = $envValues['API_KEY_OPERADOR']; Auditor = $envValues['API_KEY_AUDITOR'] }
foreach ($name in @('Admin', 'Operador', 'Auditor')) {
    if (-not $Keys[$name]) { throw "Falta la clave $name en .env. Ejecute scripts/Preparar.ps1 y reinicie con scripts/Iniciar.ps1" }
}

$client = New-Object System.Net.Http.HttpClient
$client.Timeout = [TimeSpan]::FromSeconds(60)
$results = New-Object System.Collections.Generic.List[object]
$leakPattern = '(?i)(stacktrace|stack trace| at System\.| at BankingApp\.|npgsql|postgres|password|host=|select |insert into|update account|exception|/app/|c:\\)'

# ---------- Utilidades HTTP (HttpClient: funciona igual en Windows PowerShell 5.1 y PowerShell 7) ----------
function New-Request([string]$Method, [string]$Path, $Body = $null, [string]$Key = $Keys.Admin, [string]$RawBody) {
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($Method), "$BaseUrl$Path")
    if ($Key) { [void]$request.Headers.TryAddWithoutValidation('X-Api-Key', $Key) }
    [void]$request.Headers.TryAddWithoutValidation('X-Operator', 'Prueba laboratorio errores')
    $json = $null
    if ($PSBoundParameters.ContainsKey('RawBody')) { $json = $RawBody }
    elseif ($null -ne $Body) { $json = ConvertTo-Json $Body -Depth 8 -Compress }
    if ($null -ne $json) { $request.Content = [System.Net.Http.StringContent]::new($json, [System.Text.Encoding]::UTF8, 'application/json') }
    return $request
}

function Read-Response($response) {
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $data = $null
    if ($text) { try { $data = $text | ConvertFrom-Json } catch { $data = $null } }
    $requestId = $null; $values = $null
    if ($response.Headers.TryGetValues('X-Request-Id', [ref]$values)) { $requestId = @($values)[0] }
    $retryAfter = $null; $retryValues = $null
    if ($response.Headers.TryGetValues('Retry-After', [ref]$retryValues)) { $retryAfter = @($retryValues)[0] }
    [pscustomobject]@{ Status = [int]$response.StatusCode; Body = $data; Raw = $text; RequestId = $requestId; RetryAfter = $retryAfter }
}

function Send([string]$Method, [string]$Path, $Body = $null, [string]$Key = $Keys.Admin, [string]$RawBody) {
    $params = @{ Method = $Method; Path = $Path; Body = $Body; Key = $Key }
    if ($PSBoundParameters.ContainsKey('RawBody')) { $params.RawBody = $RawBody }
    $request = New-Request @params
    try { Read-Response ($client.SendAsync($request).GetAwaiter().GetResult()) } finally { $request.Dispose() }
}

function Register([string]$Caso, [int]$Esperado, $R, [string]$Origen, [string]$Mecanismo, [string]$Nota = '', [bool]$Extra = $true) {
    $sinFugas = -not ($R.Raw -match $leakPattern)
    $correcto = ($R.Status -eq $Esperado) -and $sinFugas -and $Extra
    $requestId = if ($R.Body -and $R.Body.requestId) { $R.Body.requestId } else { $R.RequestId }
    $results.Add([pscustomobject]@{
        Caso = $Caso; Esperado = $Esperado; Obtenido = $R.Status; Codigo = $R.Body.code; Mensaje = $R.Body.message
        RequestId = $requestId; RetryAfter = $R.RetryAfter; SinDatosSensibles = $sinFugas; Correcto = $correcto
        Origen = $Origen; Mecanismo = $Mecanismo; Nota = $Nota; Respuesta = $R.Raw
    })
    $color = if ($correcto) { 'Green' } else { 'Red' }
    $mark = if ($correcto) { 'OK   ' } else { 'FALLO' }
    Write-Host ("[{0}] {1,-48} esperado {2} obtenido {3} {4} {5}" -f $mark, $Caso, $Esperado, $R.Status, $R.Body.code, $requestId) -ForegroundColor $color
    if ($Nota) { Write-Host "        $Nota" }
}

function Set-ProviderMode([string]$Mode) {
    $r = Send POST "/api/provider/mode/$Mode"
    if ($r.Status -ne 200) { throw "No se pudo cambiar el modo del proveedor a ${Mode}: $($r.Raw)" }
}
function Reset-Circuit { [void](Send POST '/api/circuit/reset') }
function Get-Account([int]$Id) { (Send GET "/api/accounts/$Id").Body }
function Get-TxCount { [long](@((Send GET '/api/dashboard').Body)[0].transactions) }
function Invoke-Docker {
    # Windows PowerShell 5.1 convierte stderr de comandos nativos en errores: se ejecuta con Continue.
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { & docker @args 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $previous }
}
function Wait-NewWindow { Write-Host '   (esperando 11 s para una nueva ventana del limitador)'; Start-Sleep -Seconds 11 }

$health = Send GET '/health' -Key ''
if ($health.Status -ne 200) { throw "La aplicacion no esta lista en ${BaseUrl}: $($health.Raw)" }
Write-Host "== Laboratorio de gestion de errores contra $BaseUrl =="

try {
    Set-ProviderMode ok
    Reset-Circuit

    # Cuentas de prueba propias: A=100 transfiere 80 dos veces en paralelo (Prueba 3 a nivel de servicio).
    Write-Host '-- Preparacion y Prueba 3a: concurrencia en el servicio (endpoint demo/concurrency)'
    $demo = (Send POST '/api/demo/concurrency').Body
    $accA = [int]$demo.accounts[0]
    $rich = [int](@($demo.balances | Where-Object { [decimal]$_.balance -eq 80 })[0].account_id)
    $empty = [int](@($demo.balances | Where-Object { [decimal]$_.balance -eq 0 })[0].account_id)
    $rejected = @($demo.attempts | Where-Object { -not $_.success })[0]
    $balancesText = (@($demo.balances) | ForEach-Object { "$($_.account_id)=$($_.balance)" }) -join ', '
    $total = (@($demo.balances) | Measure-Object -Property balance -Sum).Sum
    Register 'PG-3a Concurrencia (servicio, 2 x 80 de 100)' 409 ([pscustomobject]@{ Status = [int]$rejected.status; Body = $rejected; Raw = (ConvertTo-Json $rejected -Compress); RequestId = $null; RetryAfter = $null }) `
        'Regla de negocio tras SELECT FOR UPDATE' 'BusinessConflictException INSUFFICIENT_FUNDS + ROLLBACK' "Saldos finales: $balancesText; suma=$total" `
        (@($demo.attempts | Where-Object { $_.success }).Count -eq 1 -and [decimal]$total -eq 100)

    Write-Host '-- 400 Validacion'
    $r = Send POST '/api/customers' @{ firstName = ''; lastName = 'Perez'; email = 'no-es-correo'; city = '123' }
    Register '400 Validacion de campos del cliente' 400 $r 'Capa API (InputValidator)' 'ValidationException -> GlobalExceptionHandler' ("Campos con error: " + ((@($r.Body.errors.PSObject.Properties) | ForEach-Object { $_.Name }) -join ', '))
    $r = Send POST '/api/transfers' -RawBody '{"fromAccountId": "abc", "amount": '
    Register '400 JSON mal formado' 400 $r 'Enlace de parametros ASP.NET Core' 'BadHttpRequestException -> GlobalExceptionHandler'
    $r = Send POST '/api/transfers' @{ fromAccountId = $rich; toAccountId = $rich; amount = 10.555 }
    Register '400 Reglas de formato de la transferencia' 400 $r 'Capa API (InputValidator)' 'ValidationException' ("Campos con error: " + ((@($r.Body.errors.PSObject.Properties) | ForEach-Object { $_.Name }) -join ', '))

    Write-Host '-- 401 / 403 Autenticacion y autorizacion'
    $r = Send GET '/api/accounts' -Key ''
    Register '401 Sin credenciales' 401 $r 'Esquema ApiKey (sin cabecera X-Api-Key)' 'ApiKeyAuthenticationHandler.HandleChallengeAsync'
    $r = Send GET '/api/accounts' -Key 'clave-invalida-0000000000'
    Register '401 Credencial invalida' 401 $r 'Esquema ApiKey (clave desconocida)' 'ApiKeyAuthenticationHandler.HandleChallengeAsync'
    $r = Send POST '/api/transfers' @{ fromAccountId = $rich; toAccountId = $accA; amount = 1 } -Key $Keys.Auditor
    Register '403 Auditor intenta transferir' 403 $r 'Politica Operacion (rol Auditor)' 'ApiKeyAuthenticationHandler.HandleForbiddenAsync'
    $r = Send DELETE '/api/customers/1' -Key $Keys.Operador
    Register '403 Operador intenta eliminar cliente' 403 $r 'Politica Administracion (rol Operador)' 'ApiKeyAuthenticationHandler.HandleForbiddenAsync'

    Write-Host '-- 404 Recursos inexistentes'
    $r = Send GET '/api/customers/999999'
    Register '404 Cliente inexistente' 404 $r 'Repositorio (consulta sin filas)' 'NotFoundException CUSTOMER_NOT_FOUND'
    $r = Send POST '/api/transfers' @{ fromAccountId = $rich; toAccountId = 999999; amount = 1 }
    Register '404 Cuenta destino inexistente' 404 $r 'Repositorio dentro de la transaccion' 'NotFoundException + ROLLBACK'
    $r = Send GET '/api/ruta-que-no-existe'
    Register '404 Ruta inexistente' 404 $r 'Enrutamiento ASP.NET Core' 'UseStatusCodePages -> formato uniforme'

    Write-Host '-- 409 Conflictos de negocio'
    $r = Send POST '/api/transfers' @{ fromAccountId = $empty; toAccountId = $accA; amount = 50 }
    Register '409 Saldo insuficiente' 409 $r 'Regla de negocio (saldo)' 'BusinessConflictException INSUFFICIENT_FUNDS + ROLLBACK'
    $frozen = @((Send GET '/api/accounts').Body | Where-Object { $_.status -ne 'Active' })[0]
    if ($frozen) {
        $r = Send POST '/api/transfers' @{ fromAccountId = [int]$frozen.account_id; toAccountId = $accA; amount = 1 }
        Register "409 Cuenta $($frozen.account_id) en estado $($frozen.status)" 409 $r 'Regla de negocio (estado de cuenta)' 'BusinessConflictException ACCOUNT_NOT_ACTIVE + ROLLBACK'
    }

    Write-Host '-- Prueba 1: violacion de restriccion UNIQUE en PostgreSQL'
    $email = "lab-dup-$([Guid]::NewGuid().ToString('N').Substring(0, 10))@example.com"
    $customer = @{ firstName = 'Laboratorio'; lastName = 'Duplicado'; email = $email; city = 'Quito' }
    $first = Send POST '/api/customers' $customer
    $r = Send POST '/api/customers' $customer
    Register 'PG-1 Violacion UNIQUE (correo duplicado)' 409 $r 'PostgreSQL 23505 customer_email_key' 'Repositorio traduce a BusinessConflictException DUPLICATE_EMAIL' "Primer registro: HTTP $($first.Status); el segundo no expone el SQL"

    Write-Host '-- Prueba 2: fallo durante la transaccion y ROLLBACK'
    $beforeFrom = Get-Account $rich; $beforeTo = Get-Account $accA; $beforeTx = Get-TxCount
    $r = Send POST '/api/transfers' @{ fromAccountId = $rich; toAccountId = $accA; amount = 5; simulateError = $true }
    $afterFrom = Get-Account $rich; $afterTo = Get-Account $accA; $afterTx = Get-TxCount
    $intact = ([decimal]$beforeFrom.balance -eq [decimal]$afterFrom.balance) -and ([decimal]$beforeTo.balance -eq [decimal]$afterTo.balance) -and ($beforeTx -eq $afterTx)
    Register 'PG-2 Excepcion despues del debito (ROLLBACK)' 500 $r 'InvalidOperationException tras UPDATE de debito' 'catch en repositorio -> ROLLBACK -> TransactionAbortedException' `
        "Cuenta $rich : $($beforeFrom.balance) -> $($afterFrom.balance); cuenta $accA : $($beforeTo.balance) -> $($afterTo.balance); movimientos $beforeTx -> $afterTx; estado intacto=$intact" $intact

    $beforeFrom = Get-Account $rich; $beforeTx = Get-TxCount
    $r = Send POST '/api/transfers' @{ fromAccountId = $rich; toAccountId = $accA; amount = 5; simulateConstraintViolation = $true }
    $afterFrom = Get-Account $rich; $afterTx = Get-TxCount
    $intact = ([decimal]$beforeFrom.balance -eq [decimal]$afterFrom.balance) -and ($beforeTx -eq $afterTx)
    Register 'PG-2b Violacion FK dentro de la transaccion' 409 $r 'PostgreSQL 23503 fk_tx_destination tras debito y credito' 'ROLLBACK -> GlobalExceptionHandler (REFERENCE_CONFLICT)' `
        "Cuenta $rich : $($beforeFrom.balance) -> $($afterFrom.balance); movimientos $beforeTx -> $afterTx; estado intacto=$intact" $intact

    Write-Host '-- Prueba 3b: concurrencia con dos solicitudes HTTP simultaneas'
    $start = Get-Account $accA
    $req1 = New-Request POST '/api/transfers' @{ fromAccountId = $accA; toAccountId = $rich; amount = 15 }
    $req2 = New-Request POST '/api/transfers' @{ fromAccountId = $accA; toAccountId = $empty; amount = 15 }
    $task1 = $client.SendAsync($req1); $task2 = $client.SendAsync($req2)
    [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]@($task1, $task2))
    $p1 = Read-Response $task1.Result; $p2 = Read-Response $task2.Result
    $req1.Dispose(); $req2.Dispose()
    $final = Get-Account $accA
    $statuses = @($p1.Status, $p2.Status) | Sort-Object
    $rejectedHttp = if ($p1.Status -eq 409) { $p1 } else { $p2 }
    $expectedFinal = [decimal]$start.balance - 15
    Register 'PG-3b Concurrencia HTTP (2 x 15 de 20)' 409 $rejectedHttp 'Dos transacciones compiten por el mismo saldo' 'SELECT FOR UPDATE + INSUFFICIENT_FUNDS' `
        "Respuestas: $($statuses -join ' y '); saldo cuenta $accA : $($start.balance) -> $($final.balance)" (($statuses[0] -eq 200) -and ($statuses[1] -eq 409) -and ([decimal]$final.balance -eq $expectedFinal))

    Write-Host '-- 429 Limite de solicitudes (rol Operador, 10 transferencias / 10 s)'
    Wait-NewWindow
    $r429 = $null; $sent = 0; $last = $null
    for ($i = 1; $i -le 30; $i++) {
        $sent = $i
        $last = Send POST '/api/transfers' @{ fromAccountId = $rich; toAccountId = $accA; amount = 0.01 } -Key $Keys.Operador
        if ($last.Status -eq 429) { $r429 = $last; break }
    }
    if (-not $r429) { $r429 = $last }
    Register '429 Limite de solicitudes superado' 429 $r429 'RateLimiter politica "transferencias"' 'OnRejected -> formato uniforme + Retry-After' "Solicitud numero $sent rechazada; Retry-After=$($r429.RetryAfter) s"

    Write-Host '-- 500 Error inesperado de programacion'
    $r = Send GET '/api/demo/unexpected-error'
    Register '500 NullReferenceException' 500 $r 'Error de programacion en el endpoint' 'GlobalExceptionHandler (INTERNAL_ERROR, stack solo en log)'

    Write-Host '-- 502 / 503 / 504 Dependencia externa (proveedor via Adapter + Circuit Breaker)'
    Wait-NewWindow
    $transfer = @{ fromAccountId = $rich; toAccountId = $accA; amount = 0.01 }
    Reset-Circuit
    Set-ProviderMode invalid
    $r = Send POST '/api/transfers' $transfer
    Register '502 Proveedor devuelve contenido no JSON' 502 $r 'Proveedor modo invalid (200 text/html)' 'ProviderAdapter -> DependencyBadResponseException'
    Set-ProviderMode error
    $r = Send POST '/api/transfers' $transfer
    Register '502 Proveedor responde HTTP 500' 502 $r 'Proveedor modo error' 'ProviderAdapter -> DependencyBadResponseException'
    Reset-Circuit
    Set-ProviderMode slow
    $r = Send POST '/api/transfers' $transfer
    Register '504 Proveedor excede el tiempo de espera (3 s)' 504 $r 'Proveedor modo slow (responde a los 6 s)' 'HttpClient.Timeout -> DependencyTimeoutException'
    Set-ProviderMode fail
    $r = Send POST '/api/transfers' $transfer
    Register '503 Proveedor no disponible' 503 $r 'Proveedor modo fail (HTTP 503)' 'ProviderAdapter -> DependencyUnavailableException'
    $r = Send POST '/api/transfers' $transfer
    $circuit = (Send GET '/api/circuit').Body
    $callsBefore = (Send GET '/api/provider').Body.calls
    $r = Send POST '/api/transfers' $transfer
    $callsAfter = (Send GET '/api/provider').Body.calls
    Register '503 Circuit Breaker OPEN' 503 $r 'Tercer fallo consecutivo abre el circuito' 'CircuitOpenException (sin llamar al proveedor)' `
        "Estado: $($circuit.state); llamadas al proveedor antes/despues: $callsBefore/$callsAfter" (($circuit.state -eq 'OPEN') -and ($callsBefore -eq $callsAfter))
    Set-ProviderMode ok
    Write-Host '   (esperando 11 s: OPEN -> HALF-OPEN)'
    Start-Sleep -Seconds 11
    $r = Send POST '/api/transfers' $transfer
    $circuit = (Send GET '/api/circuit').Body
    Register 'Recuperacion HALF-OPEN -> CLOSED' 200 $r 'Proveedor recuperado' 'Llamada de prueba exitosa cierra el circuito' "Estado final: $($circuit.state)" ($circuit.state -eq 'CLOSED')

    if ($IncluirBaseDatos) {
        Write-Host '-- Prueba 4: indisponibilidad de la base de datos (docker compose stop postgres)'
        Push-Location -LiteralPath $root
        try {
            Invoke-Docker compose stop postgres | Out-Host
            Start-Sleep -Seconds 2
            $r = Send GET '/api/accounts'
            Register 'PG-4 Consulta con PostgreSQL detenido' 503 $r 'NpgsqlException (conexion rechazada / host no resuelto)' 'GlobalExceptionHandler -> DATABASE_UNAVAILABLE'
            $r = Send GET '/health' -Key ''
            Register 'PG-4 /health con PostgreSQL detenido' 503 $r 'NpgsqlException' 'GlobalExceptionHandler -> DATABASE_UNAVAILABLE'
            $r = Send POST '/api/transfers' $transfer
            Register 'PG-4 Transferencia con PostgreSQL detenido' 503 $r 'NpgsqlException al abrir la transaccion' 'Sin cambios: la transaccion no llego a iniciar'
        }
        finally {
            Invoke-Docker compose start postgres | Out-Host
            $deadline = (Get-Date).AddSeconds(90)
            do { Start-Sleep -Seconds 3; $h = Send GET '/health' -Key '' } while ($h.Status -ne 200 -and (Get-Date) -lt $deadline)
            Write-Host "   Base de datos recuperada: /health -> HTTP $($h.Status)"
            Pop-Location
        }
    }
}
finally {
    try { Set-ProviderMode ok; Reset-Circuit } catch { Write-Warning "No se pudo restaurar el proveedor: $_" }
}

# ---------- Evidencias ----------
$outDir = Join-Path $PSScriptRoot 'evidencias'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$results | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $outDir 'resultado-errores.json') -Encoding utf8
$results | Select-Object Caso, Esperado, Obtenido, Codigo, RequestId, SinDatosSensibles, Correcto, Origen, Mecanismo, Nota |
    Export-Csv -LiteralPath (Join-Path $outDir 'matriz-evidencias.csv') -NoTypeInformation -Encoding utf8

# Relacion respuesta <-> registro tecnico: lineas del log de la app que contienen cada requestId.
if (Get-Command docker -ErrorAction SilentlyContinue) {
    Push-Location -LiteralPath $root
    try {
        $logs = @(Invoke-Docker compose logs --no-color --since 30m app)
        $correlation = foreach ($row in $results | Where-Object { $_.RequestId }) {
            "===== $($row.Caso) | HTTP $($row.Obtenido) | requestId=$($row.RequestId)"
            $logs | Where-Object { $_ -like "*$($row.RequestId)*" }
        }
        $correlation | Set-Content -LiteralPath (Join-Path $outDir 'logs-por-requestId.txt') -Encoding utf8
    }
    finally { Pop-Location }
}

$results | Format-Table Caso, Esperado, Obtenido, Codigo, Correcto -AutoSize | Out-Host
$failed = @($results | Where-Object { -not $_.Correcto }).Count
Write-Host "Evidencias guardadas en $outDir"
if ($failed -gt 0) { Write-Host "ESCENARIOS CON DIFERENCIAS: $failed" -ForegroundColor Red; exit 1 }
Write-Host "TODOS LOS ESCENARIOS CORRECTOS ($($results.Count))" -ForegroundColor Green
