using System.Globalization;
using System.Threading.RateLimiting;
using BankingApp.Data;
using BankingApp.Domain;
using BankingApp.Errors;
using BankingApp.Security;
using BankingApp.Services;
using BankingApp.Validation;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
// Proteccion de informacion: no anunciar el servidor web en las respuestas.
builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

// ================ Aqui se aplico Inversion de Dependencias mediante inyeccion de contratos ================
// Tiempos de espera acotados: si PostgreSQL no responde, el fallo se detecta en segundos (Prueba 4).
var connectionString = new NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("Banking")
    ?? throw new InvalidOperationException("Falta ConnectionStrings__Banking"))
{
    Timeout = builder.Configuration.GetValue("Database:ConnectTimeoutSeconds", 5),
    CommandTimeout = builder.Configuration.GetValue("Database:CommandTimeoutSeconds", 15)
}.ConnectionString;
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<BankRepository>();
builder.Services.AddSingleton<ICustomerRepository>(sp => sp.GetRequiredService<BankRepository>());
builder.Services.AddSingleton<IBankQueries>(sp => sp.GetRequiredService<BankRepository>());
builder.Services.AddSingleton<ITransferRepository>(sp => sp.GetRequiredService<BankRepository>());
builder.Services.AddSingleton<CircuitBreaker>();
builder.Services.AddHttpClient("provider", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["ExternalServiceUrl"] ?? "http://external-service:8080/");
    client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("ExternalServiceTimeoutSeconds", 3));
});
builder.Services.AddSingleton<ITransferAuthorizer, ProviderAdapter>();
builder.Services.AddSingleton<ITransferObserver, AuditObserver>();
builder.Services.AddSingleton<ITransferObserver, NotificationObserver>();
builder.Services.AddSingleton<TransferService>();
builder.Services.AddSingleton<ITransferService, TransferProxy>();

// ================ Aqui se aplico Manejo centralizado de errores ================
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
// JSON mal formado o tipos incorrectos lanzan BadHttpRequestException (tambien en Produccion) -> 400 uniforme.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

// ================ Aqui se aplico Autenticacion (401) y Autorizacion por roles (403) ================
builder.Services.AddSingleton<ApiKeyStore>();
builder.Services.AddAuthentication(ApiKeyDefaults.Scheme)
    .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyDefaults.Scheme, _ => { });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(Policies.Lectura, policy => policy.RequireAuthenticatedUser())
    .AddPolicy(Policies.Operacion, policy => policy.RequireRole(Roles.Operador, Roles.Administrador))
    .AddPolicy(Policies.Administracion, policy => policy.RequireRole(Roles.Administrador));

// ================ Aqui se aplico Limitacion de solicitudes (429) ================
var transferLimit = builder.Configuration.GetValue("RateLimiting:TransferPermitLimit", 10);
var globalLimit = builder.Configuration.GetValue("RateLimiting:GlobalPermitLimit", 120);
var windowSeconds = builder.Configuration.GetValue("RateLimiting:WindowSeconds", 10);
static string ClientKey(HttpContext http) => http.User.Identity?.IsAuthenticated == true
    ? "usuario:" + http.User.Identity.Name
    : "ip:" + http.Connection.RemoteIpAddress;
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Limite general por cliente para toda la API.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        http.Request.Path.StartsWithSegments("/api")
            ? RateLimitPartition.GetFixedWindowLimiter("global:" + ClientKey(http), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = globalLimit, Window = TimeSpan.FromSeconds(windowSeconds), QueueLimit = 0
            })
            : RateLimitPartition.GetNoLimiter("sin-limite"));
    // Politica estricta para la operacion monetaria.
    options.AddPolicy("transferencias", http => RateLimitPartition.GetFixedWindowLimiter("transfer:" + ClientKey(http),
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = transferLimit, Window = TimeSpan.FromSeconds(windowSeconds), QueueLimit = 0
        }));
    options.OnRejected = async (context, cancellationToken) =>
    {
        var http = context.HttpContext;
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)
            ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))
            : windowSeconds;
        http.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RateLimiting").LogWarning(
            "FALLO HTTP 429 RATE_LIMIT_EXCEEDED | requestId={RequestId} | operacion={Method} {Path} | cliente={Client} | fecha={Timestamp:O}",
            RequestIdMiddleware.Get(http), http.Request.Method, http.Request.Path.Value, ClientKey(http), DateTimeOffset.UtcNow);
        await ErrorResponseWriter.WriteAsync(http, ErrorResponseWriter.Create(http, 429, "RATE_LIMIT_EXCEEDED",
            $"Se supero el limite de solicitudes permitido. Intente nuevamente en {retryAfter} segundos."), cancellationToken);
    };
});

var app = builder.Build();

// ================ Aqui se aplico Orden del pipeline: requestId -> errores -> auth -> limite -> permisos ================
app.UseMiddleware<RequestIdMiddleware>();
app.UseExceptionHandler();
app.UseStatusCodePages(ErrorResponseWriter.WriteStatusCodePageAsync);
app.UseDefaultFiles(); app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

// Sin autenticacion: permite comprobar la disponibilidad de la base de datos (503 si esta caida).
app.MapGet("/health", async (NpgsqlDataSource source) =>
{
    await using var cmd = source.CreateCommand("SELECT 1");
    await cmd.ExecuteScalarAsync();
    return Results.Ok(new { status = "ok", database = "ok" });
});

app.MapGet("/api/me", (HttpContext context) => new
{
    user = context.User.Identity?.Name,
    role = context.User.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value
}).RequireAuthorization(Policies.Lectura);

app.MapGet("/api/dashboard", (IBankQueries queries) => queries.DashboardAsync()).RequireAuthorization(Policies.Lectura);

// ---------- Clientes ----------
app.MapGet("/api/customers", (ICustomerRepository repository) => repository.ListAsync()).RequireAuthorization(Policies.Lectura);
app.MapGet("/api/customers/{id:int}", (int id, ICustomerRepository repository) =>
{
    InputValidator.ValidateId(id, "id");
    return repository.GetAsync(id);
}).RequireAuthorization(Policies.Lectura);
app.MapPost("/api/customers", async (CustomerInput input, ICustomerRepository repository) =>
{
    InputValidator.ValidateCustomer(input);
    var id = await repository.CreateAsync(input);
    return Results.Created($"/api/customers/{id}", new { id });
}).RequireAuthorization(Policies.Operacion);
app.MapPut("/api/customers/{id:int}", async (int id, CustomerInput input, ICustomerRepository repository) =>
{
    InputValidator.ValidateId(id, "id");
    InputValidator.ValidateCustomer(input);
    await repository.UpdateAsync(id, input);
    return Results.Ok(new { message = "Cliente actualizado" });
}).RequireAuthorization(Policies.Operacion);
app.MapDelete("/api/customers/{id:int}", async (int id, ICustomerRepository repository) =>
{
    InputValidator.ValidateId(id, "id");
    await repository.DeleteAsync(id);
    return Results.Ok(new { message = "Cliente eliminado logicamente; historial conservado" });
}).RequireAuthorization(Policies.Administracion);

// ---------- Cuentas y consultas ----------
app.MapGet("/api/accounts", (IBankQueries queries) => queries.AccountsAsync()).RequireAuthorization(Policies.Lectura);
app.MapGet("/api/accounts/{id:int}", (int id, IBankQueries queries) =>
{
    InputValidator.ValidateId(id, "id");
    return queries.AccountAsync(id);
}).RequireAuthorization(Policies.Lectura);
app.MapGet("/api/transactions", (IBankQueries queries) => queries.TransactionsAsync()).RequireAuthorization(Policies.Lectura);
app.MapGet("/api/loans", (IBankQueries queries) => queries.LoansAsync()).RequireAuthorization(Policies.Lectura);

// ---------- Transferencias (operacion transaccional principal) ----------
app.MapPost("/api/transfers", (TransferRequest request, HttpContext context, ITransferService service) =>
{
    InputValidator.ValidateTransfer(request);
    return service.TransferAsync(request, context.Request.Headers["X-Operator"].ToString());
}).RequireAuthorization(Policies.Operacion).RequireRateLimiting("transferencias");

// ---------- Proveedor externo y Circuit Breaker ----------
string[] providerModes = ["ok", "fail", "error", "invalid", "slow"];
app.MapGet("/api/circuit", (CircuitBreaker circuit) => circuit.Snapshot()).RequireAuthorization(Policies.Lectura);
app.MapPost("/api/circuit/reset", (CircuitBreaker circuit) =>
{
    circuit.Reset();
    return circuit.Snapshot();
}).RequireAuthorization(Policies.Administracion);
app.MapGet("/api/provider", async (IHttpClientFactory clients) =>
{
    using var response = await clients.CreateClient("provider").GetAsync("status");
    response.EnsureSuccessStatusCode();
    return Results.Content(await response.Content.ReadAsStringAsync(), "application/json");
}).RequireAuthorization(Policies.Lectura);
// Modos de simulacion controlada: ok | fail (503) | error (500 -> 502) | invalid (respuesta corrupta -> 502) | slow (-> 504)
app.MapPost("/api/provider/mode/{mode}", async (string mode, IHttpClientFactory clients) =>
{
    var normalized = mode.Trim().ToLowerInvariant();
    if (Array.IndexOf(providerModes, normalized) < 0)
        throw new ValidationException(new Dictionary<string, string[]> { ["mode"] = [$"Valores permitidos: {string.Join(", ", providerModes)}."] });
    using var response = await clients.CreateClient("provider").PostAsync($"mode/{normalized}", null);
    response.EnsureSuccessStatusCode();
    return Results.Ok(new { mode = normalized });
}).RequireAuthorization(Policies.Administracion);
// Compatibilidad con el taller anterior: true = fail, false = ok.
app.MapPost("/api/provider/{failing:bool}", async (bool failing, IHttpClientFactory clients) =>
{
    using var response = await clients.CreateClient("provider").PostAsync($"mode/{(failing ? "fail" : "ok")}", null);
    response.EnsureSuccessStatusCode();
    return Results.Ok(new { failing });
}).RequireAuthorization(Policies.Administracion);

// ---------- Demostraciones controladas ----------
// 500: error de programacion real (NullReferenceException). Se desactiva con Diagnostics:EnableFaultEndpoints=false.
app.MapGet("/api/demo/unexpected-error", (IConfiguration configuration) =>
{
    if (!configuration.GetValue("Diagnostics:EnableFaultEndpoints", true))
        throw new NotFoundException("ROUTE_NOT_FOUND", "La ruta solicitada no existe.");
    Dictionary<string, string>? settings = null;
    return Results.Ok(new { value = settings!["clave"] });
}).RequireAuthorization(Policies.Administracion);

// ================ Aqui se demostro Concurrencia: dos conexiones compiten por el mismo saldo ================
app.MapPost("/api/demo/concurrency", async (NpgsqlDataSource source, ITransferService service, BankRepository repository) =>
{
    var ids = new List<int>();
    await using (var connection = await source.OpenConnectionAsync())
    await using (var setup = await connection.BeginTransactionAsync())
    {
        await using var customer = new NpgsqlCommand("INSERT INTO customer(first_name,last_name,email,city) VALUES('Demo','Concurrencia',$1,'Quito') RETURNING customer_id", connection, setup);
        customer.Parameters.AddWithValue($"demo-{Guid.NewGuid():N}@example.com");
        var customerId = (int)(await customer.ExecuteScalarAsync())!;
        for (var i = 0; i < 3; i++)
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO account(account_number,customer_id,branch_id,account_type,opening_balance,balance,status,opened_date) VALUES($1,$2,1,'Savings',$3,$3,'Active',CURRENT_DATE) RETURNING account_id", connection, setup);
            cmd.Parameters.AddWithValue($"DEMO-{Guid.NewGuid():N}"[..30]); cmd.Parameters.AddWithValue(customerId); cmd.Parameters.AddWithValue(i == 0 ? 100m : 0m);
            ids.Add((int)(await cmd.ExecuteScalarAsync())!);
        }
        await setup.CommitAsync();
    }

    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<object> Attempt(int destination)
    {
        await start.Task;
        try
        {
            var result = await service.TransferAsync(new(ids[0], destination, 80m), "Demo concurrente");
            return new { destination, success = true, status = 200, code = result.Status, message = "Transferencia confirmada" };
        }
        // La solicitud rechazada recibe el mismo error clasificado que veria un cliente HTTP (409 INSUFFICIENT_FUNDS).
        catch (AppException ex)
        {
            return new { destination, success = false, status = ex.Status, code = ex.Code, message = ex.Message };
        }
    }
    var first = Attempt(ids[1]); var second = Attempt(ids[2]); start.SetResult();
    var attempts = await Task.WhenAll(first, second);
    return Results.Ok(new
    {
        initialBalance = 100, amountEach = 80, accounts = ids, attempts,
        balances = await repository.QueryAsync("SELECT account_id,balance FROM account WHERE account_id = ANY($1) ORDER BY account_id", ids.ToArray()),
        explanation = "FOR UPDATE serializa el acceso al saldo: una solicitud confirma (COMMIT) y la otra, al obtener el bloqueo, ve el saldo actualizado (20) y recibe 409 INSUFFICIENT_FUNDS con ROLLBACK. Si PostgreSQL detecta deadlock (40P01) o fallo de serializacion (40001) la transaccion se reintenta hasta 3 veces."
    });
}).RequireAuthorization(Policies.Administracion);

app.Run();
