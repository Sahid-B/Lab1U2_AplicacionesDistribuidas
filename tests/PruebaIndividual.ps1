<#
  Laboratorio: Gestion de errores en servicios - ejecucion INDEPENDIENTE de cada escenario.
  Cada caso prepara sus propios datos, envia una solicitud HTTP real, muestra la respuesta
  uniforme y busca en el log de la aplicacion la linea con el mismo requestId.

  Uso:  .\tests\PruebaIndividual.ps1 -Caso <caso>
  Casos: 400 401 403 404 409 429 500 502 503 504 circuito pg1 pg2 pg3 pg4
#>
param(
    [Parameter(Mandatory)][ValidateSet('400','401','403','404','409','429','500','502','503','504','circuito','pg1','pg2','pg3','pg4')]
    [string]$Caso,
    [string]$BaseUrl = 'http://localhost:5080'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$root = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $root

$envValues = @{}
Get-Content -LiteralPath (Join-Path $root '.env') | ForEach-Object { if ($_ -match '^\s*([A-Z_]+)\s*=\s*(.*)$') { $envValues[$Matches[1]] = $Matches[2].Trim() } }
$Keys = @{ Admin = $envValues['API_KEY_ADMIN']; Operador = $envValues['API_KEY_OPERADOR']; Auditor = $envValues['API_KEY_AUDITOR'] }
$client = New-Object System.Net.Http.HttpClient
$client.Timeout = [TimeSpan]::FromSeconds(60)

function Format-Json([string]$json) {
    if (-not $json) { return '' }
    $sb = New-Object System.Text.StringBuilder; $indent = 0; $inStr = $false; $esc = $false
    foreach ($c in $json.ToCharArray()) {
        if ($inStr) { [void]$sb.Append($c); if ($esc) { $esc = $false } elseif ($c -eq '\') { $esc = $true } elseif ($c -eq '"') { $inStr = $false }; continue }
        switch ($c) {
            '"' { $inStr = $true; [void]$sb.Append($c) }
            { $_ -eq '{' -or $_ -eq '[' } { $indent++; [void]$sb.Append($c).Append("`n").Append('  ' * $indent) }
            { $_ -eq '}' -or $_ -eq ']' } { $indent--; [void]$sb.Append("`n").Append('  ' * $indent).Append($c) }
            ',' { [void]$sb.Append($c).Append("`n").Append('  ' * $indent) }
            ':' { [void]$sb.Append(': ') }
            default { if (-not [char]::IsWhiteSpace($c)) { [void]$sb.Append($c) } }
        }
    }
    $sb.ToString()
}

function Send([string]$Method, [string]$Path, $Body = $null, [string]$Key = $Keys.Admin, [string]$RawBody, [switch]$Quiet, [string]$Rol = 'Administrador') {
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($Method), "$BaseUrl$Path")
    if ($Key) { [void]$request.Headers.TryAddWithoutValidation('X-Api-Key', $Key) }
    [void]$request.Headers.TryAddWithoutValidation('X-Operator', 'Laboratorio errores')
    $json = $null
    if ($PSBoundParameters.ContainsKey('RawBody')) { $json = $RawBody } elseif ($null -ne $Body) { $json = ConvertTo-Json $Body -Compress }
    if ($null -ne $json) { $request.Content = [System.Net.Http.StringContent]::new($json, [System.Text.Encoding]::UTF8, 'application/json') }
    if (-not $Quiet) {
        Write-Host ">>> $Method $Path" -ForegroundColor Cyan
        $cred = if ($Key) { "X-Api-Key: <clave $Rol>" } else { 'X-Api-Key: (sin credencial)' }
        Write-Host "    $cred" -ForegroundColor DarkCyan
        if ($json) { Write-Host "    Body: $json" -ForegroundColor DarkCyan }
    }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { $response = $client.SendAsync($request).GetAwaiter().GetResult() } finally { $request.Dispose() }
    $watch.Stop()
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $rid = $null; $v = $null; if ($response.Headers.TryGetValues('X-Request-Id', [ref]$v)) { $rid = @($v)[0] }
    $ra = $null; $v2 = $null; if ($response.Headers.TryGetValues('Retry-After', [ref]$v2)) { $ra = @($v2)[0] }
    $status = [int]$response.StatusCode
    if (-not $Quiet) {
        $color = if ($status -ge 500) { 'Red' } elseif ($status -ge 400) { 'Yellow' } else { 'Green' }
        Write-Host "<<< HTTP $status $($response.ReasonPhrase)   ($($watch.ElapsedMilliseconds) ms)" -ForegroundColor $color
        Write-Host "    X-Request-Id: $rid" -ForegroundColor DarkGray
        if ($ra) { Write-Host "    Retry-After: $ra" -ForegroundColor DarkGray }
        Write-Host (Format-Json $text)
    }
    $data = $null; if ($text) { try { $data = $text | ConvertFrom-Json } catch {} }
    [pscustomobject]@{ Status = $status; Body = $data; Raw = $text; RequestId = $rid }
}

function Docker-Run { $p = $ErrorActionPreference; $ErrorActionPreference = 'Continue'; try { & docker @args 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $p } }
function Sql([string]$query) { Docker-Run compose exec -T postgres psql -U banking -d banking_system -P pager=off -c $query }
function SqlValue([string]$query) { (Docker-Run compose exec -T postgres psql -U banking -d banking_system -tA -c $query | Select-Object -First 1).Trim() }

# Deja solo fecha, nivel y mensaje (sin los scopes de ASP.NET Core) para que la linea sea legible.
function Format-Log([string]$line) {
    $t = $line -replace '^app-\d+\s*\|\s*', ''
    if ($t -match '^(\S+ \S+ \S+) (\w+): ' ) { $stamp = $Matches[1]; $level = $Matches[2]; $msg = ($t -split ' => ')[-1]; if ($msg -match '^[\w\.]+\[\d+\] ') { $msg = $msg -replace '^[\w\.]+\[\d+\] ', '' }; return "$stamp $level`: $msg" }
    $t
}
function Show-Log($r) {
    if (-not $r.RequestId) { return }
    Start-Sleep -Milliseconds 700
    Write-Host ''
    Write-Host "--- Registro tecnico (docker compose logs app | Select-String $($r.RequestId))" -ForegroundColor Magenta
    $lines = Docker-Run compose logs --no-color --since 10m app | Where-Object { $_ -like "*$($r.RequestId)*" -and ($_ -match 'FALLO|ROLLBACK|CIRCUIT|CONCURRENCIA|COMMIT|fail:|warn:') }
    foreach ($l in $lines) { Write-Host ('  ' + (Format-Log $l)) -ForegroundColor DarkYellow }
}

function Header([string]$title, [string]$desc) {
    Write-Host ('=' * 90) -ForegroundColor White
    Write-Host " $title" -ForegroundColor White
    Write-Host " $desc" -ForegroundColor Gray
    Write-Host ('=' * 90) -ForegroundColor White
}

# Cuentas propias para cada prueba (independientes de los datos existentes).
function New-Accounts([decimal[]]$balances) {
    $tag = [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $cid = SqlValue "INSERT INTO customer(first_name,last_name,email,city) VALUES('Prueba','Laboratorio','lab-$tag@example.com','Quito') RETURNING customer_id"
    $ids = @()
    $i = 0
    foreach ($b in $balances) {
        $i++
        $ids += [int](SqlValue "INSERT INTO account(account_number,customer_id,branch_id,account_type,opening_balance,balance,status,opened_date) VALUES('LAB-$tag-$i',$cid,1,'Savings',$b,$b,'Active',CURRENT_DATE) RETURNING account_id")
    }
    return ,$ids
}
function Set-ProviderMode([string]$m) { [void](Send POST "/api/provider/mode/$m" -Quiet) }
function Reset-Circuit { [void](Send POST '/api/circuit/reset' -Quiet) }

Clear-Host
switch ($Caso) {
    '400' {
        Header 'HTTP 400 - Informacion invalida o incompleta' 'Origen: capa API (InputValidator). Mecanismo: ValidationException -> GlobalExceptionHandler'
        $r = Send POST '/api/customers' @{ firstName = ''; lastName = 'Perez'; email = 'no-es-correo'; city = '123' }
        Show-Log $r
        Write-Host ''
        $r = Send POST '/api/transfers' -RawBody '{"fromAccountId": "abc", "amount": '
        Show-Log $r
    }
    '401' {
        Header 'HTTP 401 - Acceso sin credenciales validas' 'Origen: esquema ApiKey. Mecanismo: ApiKeyAuthenticationHandler.HandleChallengeAsync'
        $r = Send GET '/api/accounts' -Key ''
        Show-Log $r
        Write-Host ''
        $r = Send GET '/api/accounts' -Key 'clave-invalida-000000000000' -Rol 'inventada'
        Show-Log $r
    }
    '403' {
        Header 'HTTP 403 - Operacion sin permisos suficientes' 'Origen: politicas por rol. Mecanismo: ApiKeyAuthenticationHandler.HandleForbiddenAsync'
        $r = Send POST '/api/transfers' @{ fromAccountId = 1; toAccountId = 2; amount = 1 } -Key $Keys.Auditor -Rol 'Auditor'
        Show-Log $r
        Write-Host ''
        $r = Send DELETE '/api/customers/1' -Key $Keys.Operador -Rol 'Operador'
        Show-Log $r
    }
    '404' {
        Header 'HTTP 404 - Recurso inexistente' 'Origen: repositorio (consulta sin filas). Mecanismo: NotFoundException -> GlobalExceptionHandler'
        $r = Send GET '/api/customers/999999'
        Show-Log $r
        Write-Host ''
        $r = Send GET '/api/accounts/999999'
        Show-Log $r
    }
    '409' {
        Header 'HTTP 409 - Conflicto de negocio (saldo insuficiente)' 'Origen: regla de negocio dentro de la transaccion. Mecanismo: BusinessConflictException + ROLLBACK'
        $ids = New-Accounts @(10, 0)
        Sql "SELECT account_id,balance,status FROM account WHERE account_id IN ($($ids -join ',')) ORDER BY account_id" | Out-Host
        $r = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 50 }
        Show-Log $r
        Write-Host ''
        Write-Host 'Estado posterior (sin cambios):' -ForegroundColor Magenta
        Sql "SELECT account_id,balance,status FROM account WHERE account_id IN ($($ids -join ',')) ORDER BY account_id" | Out-Host
    }
    '429' {
        Header 'HTTP 429 - Limite de solicitudes superado' 'Politica "transferencias": 10 solicitudes cada 10 s por usuario. Mecanismo: RateLimiter.OnRejected'
        $ids = New-Accounts @(100, 0)
        Write-Host 'Esperando 11 s para iniciar una ventana limpia del limitador...' -ForegroundColor DarkGray
        Start-Sleep -Seconds 11
        $last = $null
        for ($i = 1; $i -le 15; $i++) {
            $last = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 0.01 } -Key $Keys.Operador -Quiet
            Write-Host ("  Solicitud {0,2}: HTTP {1}" -f $i, $last.Status) -ForegroundColor $(if ($last.Status -eq 429) { 'Yellow' } else { 'Green' })
            if ($last.Status -eq 429) { break }
        }
        Write-Host ''
        $r = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 0.01 } -Key $Keys.Operador -Rol 'Operador'
        Show-Log $r
    }
    '500' {
        Header 'HTTP 500 - Error inesperado de programacion' 'NullReferenceException real en /api/demo/unexpected-error. Mecanismo: GlobalExceptionHandler (stack solo en log)'
        $r = Send GET '/api/demo/unexpected-error'
        Start-Sleep -Milliseconds 700
        Write-Host ''
        Write-Host "--- Registro tecnico (docker compose logs app | Select-String $($r.RequestId))" -ForegroundColor Magenta
        $logs = @(Docker-Run compose logs --no-color --since 10m app)
        $idx = -1; for ($k = 0; $k -lt $logs.Count; $k++) { if ($logs[$k] -like "*FALLO HTTP 500*$($r.RequestId)*") { $idx = $k } }
        if ($idx -ge 0) { Write-Host ('  ' + (Format-Log $logs[$idx])) -ForegroundColor DarkYellow; $logs[($idx + 1)..([Math]::Min($idx + 4, $logs.Count - 1))] | ForEach-Object { Write-Host ('  ' + ($_ -replace '^app-\d+\s*\|\s*', '')) -ForegroundColor DarkYellow } }
    }
    { $_ -in '502','503','504' } {
        $map = @{ '502' = @('invalid', 'HTTP 502 - Respuesta invalida del servicio externo', 'Proveedor en modo invalid (HTML en lugar de JSON). Mecanismo: ProviderAdapter -> DependencyBadResponseException');
                  '503' = @('fail', 'HTTP 503 - Servicio externo temporalmente no disponible', 'Proveedor en modo fail (responde 503). Mecanismo: ProviderAdapter -> DependencyUnavailableException');
                  '504' = @('slow', 'HTTP 504 - Tiempo de espera de la dependencia agotado', 'Proveedor en modo slow (6 s) y timeout de 3 s. Mecanismo: HttpClient.Timeout -> DependencyTimeoutException') }
        $cfg = $map[$Caso]
        Header $cfg[1] $cfg[2]
        $ids = New-Accounts @(100, 0)
        Reset-Circuit
        $m = Send POST "/api/provider/mode/$($cfg[0])"
        Write-Host ''
        $r = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 10 }
        Show-Log $r
        Set-ProviderMode ok; Reset-Circuit
        Write-Host ''
        Write-Host 'Saldos sin cambios (la transaccion no se inicio):' -ForegroundColor Magenta
        Sql "SELECT account_id,balance FROM account WHERE account_id IN ($($ids -join ',')) ORDER BY account_id" | Out-Host
    }
    'circuito' {
        Header 'HTTP 503 - Circuit Breaker OPEN' '3 fallos consecutivos del proveedor abren el circuito; luego se bloquea sin llamar al proveedor'
        $ids = New-Accounts @(100, 0)
        Reset-Circuit; Set-ProviderMode fail
        for ($i = 1; $i -le 3; $i++) {
            $x = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 1 } -Quiet
            Write-Host ("  Fallo {0}: HTTP {1} {2}" -f $i, $x.Status, $x.Body.code) -ForegroundColor Yellow
        }
        $before = (Send GET '/api/provider' -Quiet).Body.calls
        Write-Host ''
        $r = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 1 }
        $after = (Send GET '/api/provider' -Quiet).Body.calls
        Show-Log $r
        Write-Host ''
        Write-Host "Llamadas al proveedor antes/despues de la solicitud bloqueada: $before / $after" -ForegroundColor Magenta
        $c = Send GET '/api/circuit'
        Set-ProviderMode ok; Reset-Circuit
    }
    'pg1' {
        Header 'Prueba 1 - Violacion de restriccion UNIQUE (customer.email)' 'PostgreSQL 23505 -> BusinessConflictException DUPLICATE_EMAIL (409) sin exponer el SQL'
        $email = "lab-dup-$([Guid]::NewGuid().ToString('N').Substring(0, 8))@example.com"
        $c = @{ firstName = 'Laboratorio'; lastName = 'Duplicado'; email = $email; city = 'Quito' }
        $r1 = Send POST '/api/customers' $c
        Write-Host ''
        $r = Send POST '/api/customers' $c
        Show-Log $r
        Write-Host ''
        Write-Host 'Verificacion en PostgreSQL (un solo registro):' -ForegroundColor Magenta
        Sql "SELECT customer_id,first_name,last_name,email FROM customer WHERE email='$email'" | Out-Host
    }
    'pg2' {
        Header 'Prueba 2 - Fallo durante la transaccion y ROLLBACK' 'Excepcion despues del UPDATE de debito (simulateError) y violacion FK despues de debito y credito'
        $ids = New-Accounts @(100, 0)
        $q = "SELECT account_id,balance FROM account WHERE account_id IN ($($ids -join ',')) ORDER BY account_id"
        $qt = "SELECT count(*) AS movimientos FROM bank_transaction WHERE account_id IN ($($ids -join ','))"
        Write-Host 'Estado ANTES:' -ForegroundColor Magenta
        Sql $q | Out-Host; Sql $qt | Out-Host
        $r = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 40; simulateError = $true }
        Show-Log $r
        Write-Host ''
        $r = Send POST '/api/transfers' @{ fromAccountId = $ids[0]; toAccountId = $ids[1]; amount = 40; simulateConstraintViolation = $true }
        Show-Log $r
        Write-Host ''
        Write-Host 'Estado DESPUES (identico: ROLLBACK):' -ForegroundColor Magenta
        Sql $q | Out-Host; Sql $qt | Out-Host
    }
    'pg3' {
        Header 'Prueba 3 - Concurrencia: dos transferencias simultaneas sobre el mismo saldo' 'Saldo 100; dos solicitudes HTTP de 80 al mismo tiempo. SELECT ... FOR UPDATE serializa el acceso'
        $ids = New-Accounts @(100, 0, 0)
        $q = "SELECT account_id,balance FROM account WHERE account_id IN ($($ids -join ',')) ORDER BY account_id"
        Write-Host 'Estado ANTES:' -ForegroundColor Magenta
        Sql $q | Out-Host
        $mk = { param($to) $rq = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$BaseUrl/api/transfers")
            [void]$rq.Headers.TryAddWithoutValidation('X-Api-Key', $Keys.Admin); [void]$rq.Headers.TryAddWithoutValidation('X-Operator', 'Concurrencia')
            $rq.Content = [System.Net.Http.StringContent]::new((ConvertTo-Json @{ fromAccountId = $ids[0]; toAccountId = $to; amount = 80 } -Compress), [System.Text.Encoding]::UTF8, 'application/json'); $rq }
        $a = & $mk $ids[1]; $b = & $mk $ids[2]
        Write-Host ">>> 2 x POST /api/transfers en paralelo (cuenta $($ids[0]) -> $($ids[1]) y $($ids[0]) -> $($ids[2]), 80 cada una)" -ForegroundColor Cyan
        $t1 = $client.SendAsync($a); $t2 = $client.SendAsync($b)
        [System.Threading.Tasks.Task]::WaitAll([System.Threading.Tasks.Task[]]@($t1, $t2))
        $rejected = $null
        foreach ($t in @($t1, $t2)) {
            $txt = $t.Result.Content.ReadAsStringAsync().GetAwaiter().GetResult(); $st = [int]$t.Result.StatusCode
            $v = $null; $rid = $null; if ($t.Result.Headers.TryGetValues('X-Request-Id', [ref]$v)) { $rid = @($v)[0] }
            Write-Host "<<< HTTP $st" -ForegroundColor $(if ($st -eq 200) { 'Green' } else { 'Yellow' })
            Write-Host (Format-Json $txt)
            if ($st -ne 200) { $rejected = [pscustomobject]@{ RequestId = $rid } }
        }
        Show-Log $rejected
        Write-Host ''
        Write-Host 'Estado DESPUES (suma total conservada = 100, ningun saldo negativo):' -ForegroundColor Magenta
        Sql $q | Out-Host
    }
    'pg4' {
        Header 'Prueba 4 - Indisponibilidad de la base de datos' 'docker compose stop postgres -> NpgsqlException -> 503 DATABASE_UNAVAILABLE sin exponer la cadena de conexion'
        Write-Host '> docker compose stop postgres' -ForegroundColor DarkGray
        Docker-Run compose stop postgres | Out-Host
        Start-Sleep -Seconds 2
        try {
            $r = Send GET '/api/accounts'
            Show-Log $r
            Write-Host ''
            $r = Send GET '/health' -Key ''
        }
        finally {
            Write-Host ''
            Write-Host '> docker compose start postgres' -ForegroundColor DarkGray
            Docker-Run compose start postgres | Out-Host
            $deadline = (Get-Date).AddSeconds(90)
            do { Start-Sleep -Seconds 3; $h = Send GET '/health' -Key '' -Quiet } while ($h.Status -ne 200 -and (Get-Date) -lt $deadline)
            Write-Host "Base de datos recuperada: GET /health -> HTTP $($h.Status)" -ForegroundColor Green
        }
    }
}
