# Laboratorio: Gestión de errores en servicios

**Estudiante:** Rommel Sahid Bosquez Felix · **Aplicación:** Banking U2 (.NET 10 / ASP.NET Core, Npgsql, PostgreSQL 18, Docker Compose)

> Contenido para copiar en la plantilla de laboratorio. Los resultados reales (requestId, saldos, capturas) se completan con la salida de `tests/ProbarErrores.ps1 -IncluirBaseDatos` (archivos en `tests/evidencias/`).

## 1. Objetivo

Implementar una estrategia de gestión de errores en la aplicación bancaria del taller de consistencia transaccional. La estrategia incluye validaciones, excepciones personalizadas, un manejo centralizado, códigos HTTP correctos y registros de fallos con identificador de solicitud. Las pruebas controladas verifican la integridad de las operaciones y que las respuestas no expongan información sensible.

## 2. Descripción de las modificaciones realizadas

- **Excepciones con significado** (`Errors/AppExceptions.cs`): `ValidationException` (400), `NotFoundException` (404), `BusinessConflictException` (409), `TransactionAbortedException` (500 con ROLLBACK) y la familia `DependencyException`. Esta familia agrupa `DependencyBadResponseException` (502), `DependencyUnavailableException` y `CircuitOpenException` (503), y `DependencyTimeoutException` (504). Cada excepción tiene un código HTTP, un código funcional estable, un mensaje seguro y un detalle técnico que solo se registra en el log.
- **Manejo centralizado** (`Errors/GlobalExceptionHandler.cs` y `ExceptionClassifier.cs`): un único `IExceptionHandler` de ASP.NET Core clasifica cada excepción, la registra y responde con el formato uniforme. Se eliminaron los `catch` que convertían los errores en mensajes genéricos. El middleware anterior, que transformaba casi todo en 400 o 503, fue reemplazado.
- **Validación** (`Validation/InputValidator.cs`): comprueba campos obligatorios, longitudes, formato de correo y nombres, identificadores positivos, rango del monto (0,01 a 100 000) y máximo dos decimales. Además, `ThrowOnBadRequest` hace que el JSON mal formado responda 400 también en Producción.
- **Autenticación y autorización** (`Security/ApiKeyAuthentication.cs`): esquema propio con la cabecera `X-Api-Key` y los roles Administrador, Operador y Auditor. Las claves se leen de `.env` y nunca están en el código. La comparación se hace en tiempo constante.
- **Limitación de solicitudes**: `RateLimiter` de ASP.NET Core con un límite global de 120 solicitudes cada 10 s y la política `transferencias` de 10 cada 10 s por cliente. Al superar el límite responde 429 con `Retry-After`.
- **Trazabilidad** (`Errors/RequestIdMiddleware.cs`): cada solicitud recibe un `requestId`. Este identificador aparece en la cabecera `X-Request-Id`, en el cuerpo del error y en todas las líneas del log de esa solicitud (scope). El log tiene fecha y hora, nivel y una sola línea por evento.
- **PostgreSQL**: el repositorio traduce el error 23505 del correo a `DUPLICATE_EMAIL` y devuelve 404 o 409 según las reglas de negocio. El `ROLLBACK` es seguro: si la conexión se pierde, se registra y PostgreSQL descarta la transacción. Los errores 40001 y 40P01 se reintentan hasta 3 veces. La conexión tiene tiempos de espera acotados (conexión 5 s, comando 15 s). Se añadieron dos fallos simulados después del débito: una excepción (`simulateError`) y una violación de FK (`simulateConstraintViolation`).
- **Dependencia externa**: el Adapter traduce cada tipo de fallo del proveedor (sin conexión o 503 → 503; HTTP de error o contenido no JSON → 502; más de 3 s → 504). El Circuit Breaker cuenta esos fallos, conserva el tipo de excepción y, con el circuito abierto, responde 503 `CIRCUIT_OPEN` sin llamar al proveedor. El proveedor simulado tiene los modos `ok`, `fail`, `error`, `invalid` y `slow`.
- **Protección de información**: las respuestas no incluyen trazas, SQL, SqlState, cadenas de conexión ni rutas. Se quitó la cabecera `Server: Kestrel`. Los errores llevan `Cache-Control: no-store`.
- **Interfaz web**: tiene un campo para la clave API, un selector de modos del proveedor y un panel que reproduce cada código (400 a 504) mostrando la respuesta y su requestId.
- **Pruebas**: `tests/ProbarErrores.ps1` ejecuta la matriz completa y genera evidencias en JSON, CSV y los logs relacionados por requestId. `tests/Probar.ps1` del taller anterior fue actualizado.

## 3. Arquitectura de gestión de errores

```
Cliente HTTP
  │
  ▼
RequestIdMiddleware ─────────── requestId → cabecera, cuerpo y scope de log
  ▼
UseExceptionHandler ─────────── GlobalExceptionHandler + ExceptionClassifier  ◄── todas las excepciones suben aquí
  ▼
UseStatusCodePages ──────────── 404 de ruta / 405 / 415 → formato uniforme
  ▼
UseAuthentication ───────────── ApiKeyAuthenticationHandler → 401
  ▼
UseRateLimiter ──────────────── 429 + Retry-After
  ▼
UseAuthorization ────────────── políticas Lectura / Operacion / Administracion → 403
  ▼
Endpoint ── InputValidator (400)
  ▼
TransferProxy → TransferService
  ├─► ProviderAdapter ─► CircuitBreaker ─► Proveedor externo   (502 / 503 / 504 / CIRCUIT_OPEN)
  └─► BankRepository ─► transacción PostgreSQL                 (404 / 409 / ROLLBACK / 503 BD)
        └─► Observers (después del COMMIT; su fallo no revierte el dinero)
```

**Formato uniforme de error:**

```json
{
  "status": 409,
  "code": "INSUFFICIENT_FUNDS",
  "message": "Saldo insuficiente en la cuenta de origen; la transferencia fue rechazada.",
  "requestId": "req-3f9a1c0b7d2e4a11",
  "timestamp": "2026-11-25T15:04:05.123Z",
  "path": "/api/transfers"
}
```

Los errores 400 de validación agregan `errors` con el detalle por campo. **Separación cliente/log:** el cliente recibe solo lo anterior. El log guarda la misma información y además `operacion`, `usuario`, `tipo` de excepción, `fecha` y `detalle` técnico (SqlState, restricción, tabla, mensaje del proveedor). Para los 500 se guarda también el stack trace completo.

Ejemplo de línea de log del mismo fallo:

```
2026-11-25 10:04:05.130 -05:00 warn: BankingApp.Errors.GlobalExceptionHandler[0] => RequestId:req-3f9a1c0b7d2e4a11 Operacion:POST /api/transfers FALLO HTTP 409 INSUFFICIENT_FUNDS | requestId=req-3f9a1c0b7d2e4a11 | operacion=POST /api/transfers | usuario=administrador | tipo=BusinessConflictException | fecha=2026-11-25T15:04:05.1300000+00:00 | detalle=Cuenta=105; Saldo=0.00; Monto=50
```

## 4. Parte A – Identificación y clasificación de errores

| Categoría | Situaciones en la aplicación | ¿Estaba controlado antes? | Modificación |
|---|---|---|---|
| Entrada y validación | Campos vacíos, correo inválido, monto ≤ 0 o con más de 2 decimales, misma cuenta origen y destino, JSON mal formado | Parcial: un solo mensaje genérico 400, sin indicar el campo; el JSON mal formado no respondía con formato | `InputValidator` con errores por campo, `ThrowOnBadRequest`, 400 uniforme |
| Autenticación y autorización | Acceso sin credencial; Auditor que intenta transferir; Operador que intenta eliminar | No existía (solo la cabecera X-Operator) | Esquema ApiKey + roles → 401 / 403 |
| Reglas de negocio | Saldo insuficiente, cuenta Frozen o Closed, cuenta o cliente inexistente, correo duplicado | Parcial: todo era `BusinessException` → 400 (incluso "no encontrado") | 404 `NotFoundException`, 409 `BusinessConflictException` con códigos específicos |
| Persistencia y transacciones | Violación UNIQUE/FK/CHECK, excepción a mitad de la transacción, deadlock, BD caída | Parcial: ROLLBACK correcto, pero la BD caída respondía 500 y el fallo simulado respondía 400 | Traducción por SqlState, `TransactionAbortedException`, ROLLBACK seguro, reintento 40001/40P01, 503 `DATABASE_UNAVAILABLE` |
| Dependencias externas | Proveedor caído, respuesta 500, contenido corrupto, demora excesiva, circuito abierto | Parcial: todo era 503 con el mismo mensaje y no se validaba el contenido de la respuesta | 502 / 503 / 504 diferenciados, validación de `accepted` y `reference`, `CIRCUIT_OPEN` con Retry-After |
| Errores inesperados | NullReferenceException u otros errores de programación | Respondía 500 genérico pero solo con `{error}`, sin requestId | 500 `INTERNAL_ERROR` con requestId; stack trace solo en el log |
| Abuso de la API | Ráfagas de solicitudes | No existía | RateLimiter → 429 |

## 5. Parte C – Matriz de escenarios HTTP

| Código | Escenario reproducido | Solicitud | Respuesta obtenida |
|---|---|---|---|
| 400 | Información inválida o incompleta | `POST /api/customers` con nombre vacío, correo `no-es-correo` y ciudad `123` | `VALIDATION_ERROR` + `errors.firstName`, `errors.email`, `errors.city` |
| 401 | Sin credenciales válidas | `GET /api/accounts` sin `X-Api-Key` (y con una clave falsa) | `AUTHENTICATION_REQUIRED` / `INVALID_CREDENTIALS` + `WWW-Authenticate` |
| 403 | Sin permisos suficientes | `POST /api/transfers` con la clave del Auditor | `FORBIDDEN` |
| 404 | Recurso inexistente | `GET /api/customers/999999` | `CUSTOMER_NOT_FOUND` |
| 409 | Conflicto de negocio | Transferir 50 desde una cuenta con saldo 0 | `INSUFFICIENT_FUNDS` |
| 429 | Superar el límite | 11 transferencias en menos de 10 s con la misma clave | `RATE_LIMIT_EXCEEDED` + `Retry-After` |
| 500 | Error de programación | `GET /api/demo/unexpected-error` (NullReferenceException real) | `INTERNAL_ERROR`, sin detalles internos |
| 502 | Respuesta inválida del proveedor | Proveedor en modo `invalid` (HTML) o `error` (HTTP 500) y transferir | `PROVIDER_BAD_RESPONSE` |
| 503 | Indisponibilidad temporal | Proveedor en modo `fail` y transferir; luego con el circuito abierto | `PROVIDER_UNAVAILABLE` / `CIRCUIT_OPEN` |
| 504 | Tiempo de espera agotado | Proveedor en modo `slow` (6 s > 3 s) y transferir | `PROVIDER_TIMEOUT` |

En 502 y 504 la aplicación actúa como intermediaria. El cliente llama a `/api/transfers` y la aplicación llama al proveedor; el fallo ocurre en ese tramo y la transferencia nunca se inicia en PostgreSQL.

## 6. Parte D – Errores de PostgreSQL y transacciones

| Prueba | Cómo se provoca | Resultado y estado de PostgreSQL |
|---|---|---|
| 1. Violación de restricción | Registrar dos veces el mismo correo (`customer_email_key`, SqlState 23505) | 409 `DUPLICATE_EMAIL`. El SQL y el nombre de la restricción solo aparecen en el log |
| 2. Fallo durante la transacción | `simulateError: true`: se ejecuta el `UPDATE` de débito y después se lanza una excepción | 500 `TRANSACTION_ROLLED_BACK`. Log: `ROLLBACK ejecutado por InvalidOperationException`. Los saldos de ambas cuentas y el número de movimientos no cambian |
| 2b. Restricción dentro de la transacción | `simulateConstraintViolation: true`: después del débito y el crédito se inserta un movimiento con destino −1 (FK `fk_tx_destination`, 23503) | 409 `REFERENCE_CONFLICT`. ROLLBACK de los dos UPDATE |
| 3. Concurrencia | a) `/api/demo/concurrency`: dos transferencias de 80 desde un saldo de 100. b) Dos `POST /api/transfers` HTTP simultáneos de 15 desde un saldo de 20 | Una solicitud responde COMMIT/200 y la otra 409 `INSUFFICIENT_FUNDS`. Saldo final 20 (a) y 5 (b); la suma se conserva |
| 4. BD no disponible | `docker compose stop postgres` y luego consultar, `/health` y transferir | 503 `DATABASE_UNAVAILABLE` con `Retry-After`. El log registra `NpgsqlException` con la causa (host no resuelto o conexión rechazada). La respuesta no incluye host, usuario ni contraseña. Con `docker compose start postgres`, `/health` vuelve a 200 |

Comprobación del estado (se realiza antes y después de cada prueba):

```powershell
docker compose exec postgres psql -U banking -d banking_system -c "SELECT account_id, balance FROM account WHERE account_id IN (<origen>,<destino>);"
docker compose exec postgres psql -U banking -d banking_system -c "SELECT count(*) FROM bank_transaction;"
```

## 7. Matriz de evidencias

| Caso probado | Origen del error | Mecanismo de captura | Resultado obtenido | Evidencia |
|---|---|---|---|---|
| Validación (400) | `InputValidator` en la capa API | `ValidationException` → `GlobalExceptionHandler` | 400 VALIDATION_ERROR con campos | Captura + requestId |
| JSON mal formado (400) | Enlace de parámetros de ASP.NET Core | `BadHttpRequestException` → handler | 400 MALFORMED_REQUEST | Captura |
| Sin credenciales (401) | Falta `X-Api-Key` | `ApiKeyAuthenticationHandler.HandleChallengeAsync` | 401 AUTHENTICATION_REQUIRED | Captura |
| Sin permisos (403) | Rol Auditor u Operador | `HandleForbiddenAsync` (políticas) | 403 FORBIDDEN | Captura |
| Recurso inexistente (404) | Consulta sin filas | `NotFoundException` | 404 CUSTOMER_NOT_FOUND / ACCOUNT_NOT_FOUND | Captura |
| Conflicto de negocio (409) | Saldo insuficiente o cuenta Frozen | `BusinessConflictException` + ROLLBACK | 409 INSUFFICIENT_FUNDS / ACCOUNT_NOT_ACTIVE | Captura |
| Límite (429) | Más de 10 transferencias en 10 s | `RateLimiter.OnRejected` | 429 + Retry-After | Captura |
| Error inesperado (500) | NullReferenceException | `GlobalExceptionHandler` (stack solo en log) | 500 INTERNAL_ERROR | Captura + línea de log con el mismo requestId |
| Dependencia: respuesta inválida (502) | Proveedor modo invalid/error | `ProviderAdapter` → `DependencyBadResponseException` | 502 PROVIDER_BAD_RESPONSE | Captura |
| Dependencia: indisponible (503) | Proveedor modo fail | `DependencyUnavailableException` | 503 PROVIDER_UNAVAILABLE | Captura |
| Dependencia: circuito abierto (503) | 3 fallos consecutivos | `CircuitOpenException` (sin llamar al proveedor) | 503 CIRCUIT_OPEN; contador del proveedor sin cambio | Captura de `/api/circuit` |
| Dependencia: timeout (504) | Proveedor modo slow | `HttpClient.Timeout` → `DependencyTimeoutException` | 504 PROVIDER_TIMEOUT | Captura |
| Error de PostgreSQL (UNIQUE) | 23505 `customer_email_key` | Repositorio → `BusinessConflictException` | 409 DUPLICATE_EMAIL | Captura + log con SqlState |
| Error de PostgreSQL (FK) | 23503 `fk_tx_destination` | `ExceptionClassifier.FromPostgres` | 409 REFERENCE_CONFLICT + ROLLBACK | Captura + saldos |
| ROLLBACK | Excepción después del débito | `catch` del repositorio → `RollbackSafelyAsync` | 500 TRANSACTION_ROLLED_BACK; saldos iguales | Consulta psql antes y después |
| Concurrencia | Dos transferencias sobre el mismo saldo | `SELECT … FOR UPDATE` + regla de saldo | Una 200 y otra 409; saldo coherente | Salida del script + psql |
| BD no disponible | PostgreSQL detenido | `NpgsqlException` → handler | 503 DATABASE_UNAVAILABLE | Captura + log |

> Reemplazar la columna "Evidencia" con las capturas y los requestId reales de `tests/evidencias/matriz-evidencias.csv` y `logs-por-requestId.txt`.

## 8. Preguntas de análisis

**1. ¿Por qué resulta incorrecto responder HTTP 500 ante cualquier excepción? Explique dos situaciones de su aplicación que requieren respuestas diferentes.**
Un 500 indica que el servidor falló. El cliente no puede saber si debe corregir su solicitud, esperar o reintentar, y el monitoreo mezcla errores reales con usos normales de la API. En la aplicación, una transferencia desde una cuenta sin saldo no es una falla del servidor: es un conflicto con el estado actual. Debe ser 409 `INSUFFICIENT_FUNDS` y no conviene reintentarla. En cambio, si el proveedor externo no responde en 3 s, la aplicación funciona bien, pero su dependencia no: corresponde 504 `PROVIDER_TIMEOUT`, y sí tiene sentido reintentar más tarde. Del mismo modo, un correo duplicado (23505) es un 409 y un JSON mal formado es un 400. Si todos fueran 500, el Circuit Breaker y los clientes no podrían distinguir sus fallos.

**2. ¿Qué diferencias existen entre validar información en el controlador o API, comprobar reglas de negocio en el servicio y aplicar restricciones en PostgreSQL?**
La validación en la API (`InputValidator`) revisa la forma de la solicitud sin consultar el estado: campos obligatorios, tipos, longitudes, formato de correo, monto positivo con dos decimales. Rechaza pronto (400) sin abrir conexiones ni bloquear filas. Las reglas de negocio dependen del estado actual y se comprueban dentro de la transacción, después de `SELECT … FOR UPDATE`: que la cuenta exista (404), que esté activa y que tenga saldo (409). Solo ahí el resultado es fiable frente a la concurrencia. Las restricciones de PostgreSQL (`CHECK balance >= 0`, `UNIQUE email`, claves foráneas) son la última línea de defensa: garantizan la integridad aunque exista un error en el código o un acceso directo a la base. La aplicación las traduce a 409/400 sin exponer el SQL. Por ejemplo, la unicidad del correo solo puede garantizarla la base, porque dos solicitudes simultáneas podrían pasar una verificación previa en el servicio.

**3. ¿Qué sucede cuando una excepción ocurre después de modificar dos tablas, pero antes de confirmar la transacción? Explique el efecto sobre la atomicidad.**
Las modificaciones existen solo dentro de la transacción abierta y no son visibles para otras sesiones (READ COMMITTED). En la prueba 2b ya se ejecutaron el débito y el crédito en `account`, y falla el `INSERT` en `bank_transaction` (FK 23503). El `catch` del repositorio ejecuta `ROLLBACK`, PostgreSQL descarta los dos UPDATE y libera los bloqueos `FOR UPDATE`. El resultado es "todo o nada": ningún saldo cambia y no queda un movimiento parcial. Si el ROLLBACK explícito no se puede enviar porque la conexión se perdió, PostgreSQL descarta la transacción no confirmada al cerrar la sesión. La atomicidad se mantiene porque nunca se llegó al `COMMIT`.

**4. ¿Qué diferencias existen entre un fallo inesperado del servidor, una dependencia temporalmente indisponible y un tiempo de espera agotado?**
- **500, fallo inesperado:** un defecto en nuestro propio código, como el `NullReferenceException` de `/api/demo/unexpected-error`. Reintentar no lo arregla; hay que corregir el código. Se registra con el stack trace.
- **503, dependencia indisponible:** el proveedor rechaza la conexión o responde 503 de inmediato, o el circuito está abierto. Es temporal y se informa `Retry-After` (10 s). La base de datos caída también es 503.
- **504, tiempo agotado:** la dependencia aceptó la solicitud, pero no respondió dentro del límite (3 s del `HttpClient`). No se sabe si el proveedor la procesó; por eso la transferencia no se ejecuta en PostgreSQL y la operación es segura de reintentar.
Los dos últimos cuentan como fallos del Circuit Breaker; el 500 no.

**5. ¿Qué información debería recibir el cliente cuando ocurre una excepción inesperada y qué información debería conservarse en los registros técnicos?**
El cliente recibe solo `status` 500, `code` `INTERNAL_ERROR`, un mensaje genérico, el `requestId`, `timestamp` y `path`. No recibe trazas, nombres de clases, SQL, cadenas de conexión ni rutas internas, porque serían información útil para un atacante. El log conserva el requestId, la operación (método y ruta), el usuario, la fecha, el tipo de excepción, el mensaje técnico y el stack trace completo. Con el requestId que el usuario reporta, `docker compose logs app | Select-String <requestId>` muestra exactamente qué falló.

**6. ¿Cómo se relaciona el manejo de excepciones con el patrón Circuit Breaker implementado anteriormente? Explique cómo se comporta el sistema mientras el circuito está abierto.**
El Circuit Breaker se alimenta de las excepciones tipadas del Adapter. Cada `DependencyException` (502, 503 o 504) cuenta como fallo y se vuelve a lanzar con su mismo tipo, de modo que el manejador global responde el código correcto. Los errores de negocio o de programación no cuentan, porque no indican que el proveedor esté fallando. Al tercer fallo consecutivo el circuito pasa a OPEN. Mientras está abierto, cada transferencia lanza de inmediato `CircuitOpenException`, que responde 503 `CIRCUIT_OPEN` con `Retry-After` igual a los segundos restantes. No se llama al proveedor (el contador `calls` no aumenta), no se abre ninguna transacción y no se bloquean filas. Las consultas que no dependen del proveedor siguen funcionando. Tras 10 s pasa a HALF-OPEN y deja pasar una sola llamada de prueba: si tiene éxito, el circuito vuelve a CLOSED; si falla, vuelve a OPEN.

**7. ¿Qué problemas pueden producirse si un bloque catch ignora una excepción, devuelve una respuesta exitosa o permite continuar una operación incompleta?**
- Si se ignora la excepción después del débito y el código sigue hasta el `COMMIT`, se confirma una transferencia parcial: el dinero sale de una cuenta y no llega a la otra. Esto rompe la atomicidad y la consistencia.
- Si se devuelve 200 ante un fallo, el cliente cree que la transferencia se hizo y no reintenta. La auditoría registra operaciones falsas y el Circuit Breaker no se entera de los fallos del proveedor.
- Si se oculta el error, se pierde el diagnóstico: no hay log, ni requestId, ni causa. Los defectos quedan en producción.
- Una transacción no cerrada puede dejar bloqueos `FOR UPDATE` y conexiones ocupadas, lo que provoca demoras en otras operaciones.

Por eso, en la aplicación el único `catch` que no relanza está en los observadores. Esos observadores se ejecutan después del COMMIT y su fallo no afecta el dinero: se registra y se informa como advertencia.

## 9. Conclusiones

- Clasificar los errores con excepciones propias y un único manejador elimina los `try/catch` repetidos. Cada problema obtiene el código HTTP que le corresponde: 400, 401, 403, 404, 409, 429, 500, 502, 503 o 504.
- El requestId une la respuesta segura que recibe el cliente con el detalle técnico del log. Así se puede diagnosticar sin exponer información sensible.
- Toda excepción dentro de la transacción provoca ROLLBACK, y las restricciones de PostgreSQL actúan como última defensa. Tras cada fallo, la base permanece en un estado válido.
- Distinguir 502, 503 y 504 permite que el Circuit Breaker y los clientes reaccionen correctamente ante fallos de las dependencias.
