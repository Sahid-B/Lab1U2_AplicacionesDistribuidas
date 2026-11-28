# Banking U2 — Consistencia transaccional + Gestion de errores en servicios

Aplicacion web .NET 10 / ASP.NET Core, Npgsql 10.0.3 y PostgreSQL 18.
Estudiante: Rommel Sahid Bosquez Felix. Dominio asignado: Banking System.
Incluye Docker Compose con aplicacion, PostgreSQL y proveedor externo simulado.
No requiere instalar .NET ni PostgreSQL en la otra PC si se ejecuta con Docker.

## Iniciar en Windows

Instalar Docker Desktop con contenedores Linux y **abrirlo**. Esperar a que el motor este listo.
La primera compilacion necesita Internet para descargar imagenes y NuGet.
En PowerShell, dentro de esta carpeta:

```powershell
cd 'C:\Users\Usuario\Desktop\Aplicación de consistencia transaccional_U2'
powershell -ExecutionPolicy Bypass -File .\scripts\Iniciar.ps1
docker compose ps
docker compose logs -f app
```

Abrir **http://localhost:5080**. Ctrl+C solo sale de la vista de logs.
`Iniciar.ps1` prepara el .env y construye las imagenes desde una carpeta temporal
sin tildes para evitar un fallo gRPC de Docker BuildKit en Windows con la ruta
`Aplicación`. El codigo queda en la carpeta original. Finalmente ejecuta
`docker compose up -d --no-build`. Para reconstruir tras editar, repetir Iniciar.ps1.
En una ruta sin tildes tambien puede usarse Preparar.ps1 y `docker compose up --build -d`.
Desde el laboratorio de gestion de errores la API exige una **clave API** (cabecera `X-Api-Key`).
`Iniciar.ps1` muestra las tres claves de `.env`; copie `API_KEY_ADMIN` en el campo *Clave API*
de la web. El campo Operador sigue identificando al actor para el Proxy (cabecera `X-Operator`).
El proveedor simulado solo autoriza, no realiza pagos ni efectos monetarios externos.

El script Preparar genera `.env` con contrasena aleatoria, puertos y claves API aleatorias.
Variables: POSTGRES_PASSWORD (obligatoria), POSTGRES_PORT (55432), APP_PORT (5080),
API_KEY_ADMIN, API_KEY_OPERADOR, API_KEY_AUDITOR (obligatorias; si un `.env` antiguo no las
tiene, Preparar.ps1 las agrega sin tocar la contrasena existente).
No subir `.env` al repositorio ni incluirlo en el ZIP. Cada PC puede generar el suyo.
Si algun puerto esta ocupado, cambiarlo en `.env` y ejecutar de nuevo Compose.
Los datos SQL se cargan automaticamente solo al crear un volumen vacio.
No ejecutar el SQL MySQL de `original/` en PostgreSQL.

## Laboratorio: gestion de errores en servicios

Continuacion del taller anterior sobre la misma aplicacion, base de datos y tecnologia.

### Arquitectura de gestion de errores

```
Solicitud HTTP
  -> RequestIdMiddleware        genera/propaga X-Request-Id y abre un scope de log con requestId
  -> UseExceptionHandler        GlobalExceptionHandler (IExceptionHandler): UNICO punto de captura
  -> UseStatusCodePages         404 de ruta / 405 / 415 vacios -> formato uniforme
  -> UseAuthentication          ApiKeyAuthenticationHandler: 401 (falta o clave invalida)
  -> UseRateLimiter             429 con Retry-After (global y politica "transferencias")
  -> UseAuthorization           politicas por rol: 403
  -> Endpoint                   InputValidator (400) -> servicio -> Adapter/CircuitBreaker -> repositorio
```

Los endpoints y servicios **no tienen try/catch repetidos**: lanzan excepciones con significado
(`Errors/AppExceptions.cs`) y `ExceptionClassifier` las convierte en el codigo HTTP correcto.
Solo lo verdaderamente inesperado termina en 500, con un mensaje generico.

| Excepcion / origen | HTTP | code |
|---|---|---|
| ValidationException (InputValidator, Proxy) | 400 | VALIDATION_ERROR (+ `errors` por campo) |
| BadHttpRequestException (JSON mal formado) | 400 | MALFORMED_REQUEST |
| Sin X-Api-Key / clave invalida | 401 | AUTHENTICATION_REQUIRED / INVALID_CREDENTIALS |
| Rol sin permiso | 403 | FORBIDDEN |
| NotFoundException / ruta inexistente | 404 | CUSTOMER_NOT_FOUND, ACCOUNT_NOT_FOUND, ROUTE_NOT_FOUND |
| BusinessConflictException | 409 | INSUFFICIENT_FUNDS, ACCOUNT_NOT_ACTIVE, DUPLICATE_EMAIL |
| PostgreSQL 23505 / 23503 / 23514 / 40001-40P01 | 409 | DUPLICATE_RESOURCE, REFERENCE_CONFLICT, CONSTRAINT_CONFLICT, CONCURRENCY_CONFLICT |
| Limite superado | 429 | RATE_LIMIT_EXCEEDED (+ Retry-After) |
| Error de programacion | 500 | INTERNAL_ERROR |
| Excepcion inesperada dentro de una transaccion | 500 | TRANSACTION_ROLLED_BACK |
| Proveedor: HTTP de error o contenido invalido | 502 | PROVIDER_BAD_RESPONSE |
| Proveedor caido / 503, circuito abierto | 503 | PROVIDER_UNAVAILABLE, CIRCUIT_OPEN (+ Retry-After) |
| PostgreSQL no disponible (NpgsqlException) | 503 | DATABASE_UNAVAILABLE |
| Proveedor sin respuesta en 3 s | 504 | PROVIDER_TIMEOUT |

Formato uniforme (lo unico que recibe el cliente):

```json
{ "status": 409, "code": "INSUFFICIENT_FUNDS", "message": "Saldo insuficiente en la cuenta de origen; la transferencia fue rechazada.",
  "requestId": "req-3f9a1c0b7d2e4a11", "timestamp": "2026-11-25T15:04:05Z", "path": "/api/transfers" }
```

El detalle tecnico (SqlState, restriccion, excepcion, stack trace de los 500) solo va al log,
en una linea con el mismo requestId:

```powershell
docker compose logs app | Select-String req-3f9a1c0b7d2e4a11
```

### Roles y claves (cabecera X-Api-Key)

| Rol | Variable .env | Puede |
|---|---|---|
| Administrador | API_KEY_ADMIN | Todo: eliminar clientes, modos del proveedor, demos |
| Operador | API_KEY_OPERADOR | Consultar, crear/editar clientes, transferir |
| Auditor | API_KEY_AUDITOR | Solo consultar (GET) |

`/health` y la interfaz web estatica no requieren clave.

### Simulacion del proveedor externo

`POST /api/provider/mode/{modo}` (Administrador) o el selector del Laboratorio en la web:

| Modo | Proveedor responde | La aplicacion responde |
|---|---|---|
| ok | 200 `{accepted, reference}` | 200 COMMIT |
| invalid | 200 con HTML (no JSON) | 502 PROVIDER_BAD_RESPONSE |
| error | 500 | 502 PROVIDER_BAD_RESPONSE |
| fail | 503 | 503 PROVIDER_UNAVAILABLE |
| slow | despues de 6 s (timeout de la app: 3 s) | 504 PROVIDER_TIMEOUT |

Cada 502/503/504 cuenta como fallo del Circuit Breaker; al tercero se abre y las siguientes
solicitudes reciben 503 CIRCUIT_OPEN **sin llamar al proveedor**. `POST /api/circuit/reset` lo cierra.
Tambien puede detenerse el contenedor del proveedor (`docker compose stop external-service`) -> 503.

### Ejecutar la matriz de pruebas del laboratorio

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\ProbarErrores.ps1
# Incluye la Prueba 4 (detiene y vuelve a iniciar PostgreSQL):
powershell -ExecutionPolicy Bypass -File .\tests\ProbarErrores.ps1 -IncluirBaseDatos
```

Genera en `tests/evidencias/`: `resultado-errores.json` (respuestas completas),
`matriz-evidencias.csv` (tabla para el informe) y `logs-por-requestId.txt` (respuesta <-> log).
Cada escenario verifica tambien que la respuesta no contenga trazas, SQL, credenciales ni rutas.

| Prueba | Como se provoca | Resultado esperado |
|---|---|---|
| 400 | Cliente con nombre vacio y correo invalido; JSON mal formado; monto con 3 decimales | VALIDATION_ERROR con campos / MALFORMED_REQUEST |
| 401 | GET /api/accounts sin X-Api-Key o con clave falsa | AUTHENTICATION_REQUIRED / INVALID_CREDENTIALS |
| 403 | Auditor transfiere; Operador elimina cliente | FORBIDDEN |
| 404 | GET /api/customers/999999; transferencia a cuenta 999999 | CUSTOMER_NOT_FOUND / ACCOUNT_NOT_FOUND |
| 409 | Transferir sin saldo; cuenta Frozen | INSUFFICIENT_FUNDS / ACCOUNT_NOT_ACTIVE |
| 429 | Mas de 10 transferencias en 10 s con la misma clave | RATE_LIMIT_EXCEEDED + Retry-After |
| 500 | GET /api/demo/unexpected-error (NullReferenceException real) | INTERNAL_ERROR sin detalles |
| 502 | Proveedor en modo invalid o error | PROVIDER_BAD_RESPONSE |
| 503 | Proveedor en modo fail; luego circuito abierto | PROVIDER_UNAVAILABLE / CIRCUIT_OPEN |
| 504 | Proveedor en modo slow | PROVIDER_TIMEOUT |
| PG-1 | Registrar dos veces el mismo correo | 409 DUPLICATE_EMAIL (23505 solo en log) |
| PG-2 | Transferencia con `simulateError: true` (fallo tras el debito) | 500 TRANSACTION_ROLLED_BACK; saldos y movimientos iguales |
| PG-2b | `simulateConstraintViolation: true` (FK invalida tras debito y credito) | 409 REFERENCE_CONFLICT; saldos iguales |
| PG-3 | Dos transferencias simultaneas de 15 desde un saldo de 20 | una 200 y otra 409 INSUFFICIENT_FUNDS; saldo final 5 |
| PG-4 | `docker compose stop postgres` y consultar | 503 DATABASE_UNAVAILABLE; luego `docker compose start postgres` |

### Ejecutar cada escenario de forma independiente

Cada caso prepara sus propias cuentas de prueba, envia la solicitud HTTP real, muestra la respuesta
uniforme y busca en `docker compose logs app` la linea con el mismo requestId (util para la revision practica).

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\PruebaIndividual.ps1 -Caso 409
# Casos: 400 401 403 404 409 429 500 502 503 504 circuito pg1 pg2 pg3 pg4
```

En Antigravity / VS Code tambien estan como tareas: **Terminal > Run Task > `Lab: prueba <caso>`**
(`.vscode/tasks.json`), junto con `Lab: levantar contenedores` y `Lab: estado docker`.

Prueba 4 manual:

```powershell
docker compose stop postgres
# En la web o con la API: cualquier consulta responde 503 DATABASE_UNAVAILABLE
docker compose logs --tail 20 app      # NpgsqlException con detalle tecnico y requestId
docker compose start postgres          # /health vuelve a responder 200
```

Verificar el estado de PostgreSQL despues de un ROLLBACK:

```powershell
docker compose exec postgres psql -U banking -d banking_system -c "SELECT account_id, balance FROM account WHERE account_id IN (1,2);"
docker compose exec postgres psql -U banking -d banking_system -c "SELECT count(*) FROM bank_transaction;"
```

### Archivos nuevos o modificados

| Archivo | Contenido |
|---|---|
| src/BankingApp/Errors/AppExceptions.cs | Excepciones propias con status, code, mensaje seguro y detalle tecnico |
| src/BankingApp/Errors/ExceptionClassifier.cs | Mapeo excepcion -> HTTP, incluida la traduccion de SqlState de PostgreSQL |
| src/BankingApp/Errors/GlobalExceptionHandler.cs | Manejador global (IExceptionHandler) y registro de fallos |
| src/BankingApp/Errors/RequestIdMiddleware.cs | requestId en cabecera, cuerpo y scope de logs |
| src/BankingApp/Errors/ErrorResponse.cs | Formato uniforme y paginas de estado (404/405/415) |
| src/BankingApp/Security/ApiKeyAuthentication.cs | Autenticacion por clave API y roles (401/403) |
| src/BankingApp/Validation/InputValidator.cs | Obligatorios, tipos, rangos y formatos (400) |
| src/BankingApp/Data/BankRepository.cs | 404/409 de negocio, ROLLBACK seguro, reintento ante deadlock, fallos simulados |
| src/BankingApp/Services/ExternalIntegration.cs | Adapter traduce fallos a 502/503/504; Circuit Breaker conserva el tipo |
| src/BankingApp/Program.cs | Pipeline, politicas, limitador y endpoints nuevos |
| src/BankingApp/appsettings.json | Logs con fecha y scopes, tiempos de espera, limites |
| src/ExternalService/Program.cs | Modos ok/fail/error/invalid/slow |
| tests/ProbarErrores.ps1 | Matriz automatizada y evidencias |
| tests/PruebaIndividual.ps1 | Ejecucion independiente de cada escenario con su log por requestId |
| .vscode/tasks.json | Tareas del IDE para levantar Docker y ejecutar cada prueba |

## Pantallas

- Resumen: conteos, ultimos movimientos y prestamos con pagos relacionados.
- Clientes: listar, buscar, crear, editar y eliminar logicamente.
- Cuentas: relaciones, estado y saldo; se dispone de 100 cuentas iniciales.
- Transferencias: seleccionar cuentas activas, monto y error simulado opcional.
- Laboratorio: prueba concurrente, modos de fallo del proveedor, historial Circuit Breaker y
  botones que reproducen cada codigo de la matriz HTTP (400 a 504) mostrando la respuesta y su requestId.

## Entrar a Docker y consultar las tablas

```powershell
# Consola SQL directamente dentro del contenedor
docker compose exec postgres psql -U banking -d banking_system
```

Dentro de psql:

```sql
\dt
SELECT * FROM customer LIMIT 10;
SELECT account_id, account_number, balance, status FROM account ORDER BY account_id;
SELECT * FROM bank_transaction ORDER BY transaction_id DESC LIMIT 10;
SELECT * FROM loan LIMIT 10;
SELECT * FROM loan_payment LIMIT 10;
SELECT * FROM branch;
\q
```

Una sola consulta desde PowerShell:

```powershell
docker compose exec postgres psql -U banking -d banking_system -c 'SELECT COUNT(*) FROM customer;'
# Consola Linux del contenedor PostgreSQL
docker compose exec postgres sh
# salir con: exit
```

Para pgAdmin 4: registrar servidor, host `localhost`, puerto `55432`,
maintenance database `banking_system`, usuario `banking`, contrasena de tu `.env`.
Desde pgAdmin instalado en la PC se usa localhost; desde app en Docker se usa postgres.

## Pruebas del taller

1. CRUD: crear, editar y eliminar un cliente. El borrado logico conserva sus relaciones.
2. COMMIT: elegir dos cuentas Active con saldo suficiente y transferir 10.
   Se actualizan ambos saldos y aparece un movimiento; se muestran los dos observadores.
3. ROLLBACK: anotar ambos saldos y el numero de movimientos, marcar error simulado
   y transferir. El error ocurre **despues** del debito; los dos saldos y el historial
   permanecen iguales. El saldo sigue protegido por CHECK y claves foraneas.
4. Concurrencia: proveedor disponible y circuito cerrado; pulsar Ejecutar dos operaciones.
   Crea un cliente y tres cuentas nuevas para cada prueba (100, 0, 0).
   Dos solicitudes transfieren 80 desde el mismo origen; debe haber un COMMIT y
   un rechazo por saldo insuficiente. Saldo origen 20 y suma de saldos 100.
   Se usan conexiones independientes, READ COMMITTED y SELECT FOR UPDATE en orden de ID.
5. Durabilidad: anotar el ID del ultimo movimiento confirmado. Ejecutar:

```powershell
docker compose restart app postgres
docker compose ps
docker compose exec postgres psql -U banking -d banking_system -c 'SELECT * FROM bank_transaction ORDER BY transaction_id DESC LIMIT 5;'
```

Esperar que PostgreSQL este disponible, actualizar la web y comprobar el ID y los saldos.
El volumen `banking_data` conserva los datos con restart y con `docker compose down`.
**No usar `docker compose down -v`: elimina el volumen con los datos.**

6. Proxy: enviar una transferencia y mirar logs de app, que muestran operador, fecha y cuenta.
   Una llamada API sin cabecera X-Operator es rechazada antes de ejecutar el servicio real.
7. Observer: despues de COMMIT, AuditObserver y NotificationObserver reaccionan.
   Se ven en logs y en el resultado web. Son notificaciones de demostracion en memoria/logs;
   un fallo posterior al COMMIT no debe presentarse como una transferencia revertida.
8. Adapter: logs ADAPTER muestran conversion de Amount a value y cuentas a code;
   el proveedor expone POST /executeTransaction con una interfaz distinta.
9. Circuit Breaker: pulsar Provocar fallo; intentar tres transferencias validas.
   El circuito pasa a OPEN; la cuarta no aumenta `provider.calls`.
   Esperar 10 segundos dejando el proveedor fallando y enviar: HALF-OPEN -> OPEN.
   Recuperar servicio, esperar 10 segundos y enviar: HALF-OPEN -> CLOSED.
   HALF-OPEN es transitorio; su evidencia queda en el historial y logs.
   El estado es compartido por solicitudes dentro de una instancia app; reiniciar app
   reinicia el circuito. Los saldos persistentes no se reinician.

Prueba automatizada del taller anterior (deja datos de demostracion; usa API_KEY_ADMIN de .env):

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\Probar.ps1
```

Para otro puerto: agregar `-BaseUrl http://localhost:PUERTO`.
El script verifica CRUD, COMMIT, ROLLBACK, concurrencia, Proxy, dos observadores,
Adapter y transiciones OPEN/HALF-OPEN/CLOSED, incluida recuperacion fallida.
La durabilidad se verifica con el reinicio descrito arriba.

## Arquitectura y comentarios en el codigo

Cliente web -> endpoints ASP.NET Core -> ITransferService / TransferProxy -> TransferService
-> ITransferAuthorizer / ProviderAdapter / CircuitBreaker -> proveedor externo simulado.
Tras autorizar: ITransferRepository / BankRepository -> transaccion PostgreSQL.
Tras COMMIT: ITransferObserver -> AuditObserver + NotificationObserver.

| Concepto | Ubicacion y aplicacion |
|---|---|
| S | Data/BankRepository persiste; Services/Transfers coordina; web presenta |
| O | Coleccion de observadores extensible por inyeccion sin modificar TransferService |
| L | AuditObserver y NotificationObserver cumplen el mismo contrato intercambiable |
| I | Contratos separados de clientes, consultas, transferencias, autorizacion y observadores |
| D | TransferService depende de ITransferRepository, ITransferAuthorizer e ITransferObserver |
| Proxy | Services/Transfers.cs, mismo contrato ITransferService que servicio real |
| Observer | Publicacion posterior a COMMIT, dos reacciones separadas |
| Adapter | Services/ExternalIntegration.cs, transforma interfaz al formato externo |
| Circuit Breaker | Services/ExternalIntegration.cs, 3 fallos y espera de 10 segundos |
| Atomicidad | Data/BankRepository.cs, transaccion, error tras debito, rollback explicito |
| Consistencia | db/01_banking.sql, CHECK, NOT NULL, UNIQUE y claves foraneas |
| Aislamiento | FOR UPDATE ordenado; se comprueba saldo despues de adquirir bloqueo |
| Durabilidad | CommitAsync y volumen Compose para PostgreSQL |

Los archivos incluyen comentarios `================ Aqui se aplico ... ================`.
Los logs de auditoria y notificacion son evidencia de Observer, no un registro bancario
persistente adicional: el historial monetario persistente es bank_transaction.

## Base y adaptaciones

Original suministrado: banking-db-practice-main/sql, repositorio de referencia
https://github.com/nishanaryal/banking-db-practice (copia original en original/).
Se conservan seis tablas, datos de muestra, indices y cuatro vistas.
Tablas: customer, account, bank_transaction, loan, loan_payment, branch.
El flujo principal usa clientes, cuentas y movimientos; prestamos/pagos se visualizan relacionados.
Se conservaron tablas auxiliares necesarias para no romper claves foraneas del original.

Cambios: UPDATE JOIN de MySQL -> UPDATE con subconsultas correlacionadas;
DATETIME -> TIMESTAMP; ENUM -> VARCHAR con CHECK;
AUTO_INCREMENT -> IDENTITY; retiro de USE, ENGINE, FOREIGN_KEY_CHECKS y CREATE DATABASE MySQL;
sincronizacion de secuencias despues de IDs explicitos; identidades para customer/account;
is_deleted para clientes; restricciones de nombres no vacios.
sp_transfer se adapto a PL/pgSQL sin COMMIT interno y con orden estable de bloqueos.
La aplicacion implementa la transaccion en C# para demostrar manejo transaccional.
No se migraron los otros procedimientos MySQL ni las respuestas de ejercicios,
que no son necesarios para el flujo del programa.

Referencias tecnicas: https://www.npgsql.org/doc/basic-usage.html
y https://www.nuget.org/packages/Npgsql/10.0.3 .

## Backup, restauracion y traslado a otra PC

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Respaldar.ps1
# Restaurar en OTRA base nueva para verificar sin borrar la actual
powershell -ExecutionPolicy Bypass -File .\scripts\Restaurar.ps1
docker compose exec postgres psql -U banking -d banking_restored -c '\dt'
```

`Respaldar.ps1` usa pg_dump -F c dentro del contenedor y copia el binario a
`backups/BD_BosquezFelixRommelSahid.backup` sin redireccion de PowerShell.
Incluye estructura, relaciones, restricciones y datos presentes al respaldar.
`Restaurar.ps1` crea una base nueva; si el nombre ya existe se detiene para no sobrescribirla.
Para elegir otro archivo o nombre: `-File backups/archivo.backup -Database banking_otra`.

Mover el codigo y el backup a la otra PC, instalar/abrir Docker Desktop, generar su .env,
ejecutar Compose y restaurar el backup. Los volumenes NO se trasladan al copiar la carpeta.
Para usar la base restaurada en la app, cambiar en docker-compose.yml
`ConnectionStrings__Banking: ... Database=banking_restored; ...` y ejecutar
`docker compose up -d app`. En pgAdmin seleccionar esa misma base.
No modificar POSTGRES_DB de un volumen existente esperando que lo vuelva a inicializar.

## Ejecucion local opcional y estructura

Con SDK .NET 10 y PostgreSQL configurado, cargar db/01_banking.sql en una base vacia.
Definir ConnectionStrings__Banking y ExternalServiceUrl como variables de entorno.
Ejecutar ExternalService en un puerto y BankingApp en otro con dotnet run --project.
Para Docker no se requiere este procedimiento ni scaffolding EF/Identity.
El ejemplo PrimeVideo se uso como referencia de comandos; el dominio implementado es bancario.

Para detener conservando datos: `docker compose down`.
Para volver a iniciar: `docker compose up -d`.
Para consultar errores: `docker compose logs --tail 100 app postgres external-service`.

Codigo en src/, base en db/, utilidades en scripts/, pruebas en tests/.
Antes de entregar un ZIP, excluir .env, .git, bin, obj, .vs, logs, informe/, respaldos y archivos temporales.
Conservar csproj, packages.lock.json, SQL, Dockerfile, Compose, scripts y backup.
Este proyecto entrega el programa y las instrucciones; no genera el informe PDF.
