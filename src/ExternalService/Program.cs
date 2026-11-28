var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
var mode = "ok";
var calls = 0;
var slowDelay = TimeSpan.FromSeconds(builder.Configuration.GetValue("SlowDelaySeconds", 6));
string[] modes = ["ok", "fail", "error", "invalid", "slow"];

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/status", () =>
{
    var current = Volatile.Read(ref mode);
    return new { mode = current, failing = current != "ok", calls = Volatile.Read(ref calls) };
});

// ================ Aqui se simulan fallos controlados del proveedor externo ================
//   ok      -> 200 con {accepted, reference}
//   fail    -> 503 (indisponibilidad temporal)        => la aplicacion responde 503
//   error   -> 500 (fallo interno del proveedor)      => la aplicacion responde 502
//   invalid -> 200 con contenido corrupto (no JSON)   => la aplicacion responde 502
//   slow    -> responde despues del tiempo de espera  => la aplicacion responde 504
// "true"/"false" se aceptan por compatibilidad con el taller anterior.
app.MapPost("/mode/{value}", (string value) =>
{
    var normalized = value.Trim().ToLowerInvariant() switch { "true" => "fail", "false" => "ok", var other => other };
    if (Array.IndexOf(modes, normalized) < 0) return Results.BadRequest(new { error = "Modo no soportado", modes });
    Volatile.Write(ref mode, normalized);
    return Results.Ok(new { mode = normalized });
});

// Interfaz del proveedor diferente de ITransferAuthorizer.AuthorizeAsync de nuestra aplicacion.
app.MapPost("/executeTransaction", async (ProviderRequest request) =>
{
    Interlocked.Increment(ref calls);
    switch (Volatile.Read(ref mode))
    {
        case "fail":
            return Results.Json(new { error = "Proveedor temporalmente fuera de servicio" }, statusCode: 503);
        case "error":
            return Results.Json(new { error = "Fallo interno del proveedor" }, statusCode: 500);
        case "invalid":
            return Results.Text("<html><body>respuesta corrupta</body></html>", "text/html");
        case "slow":
            await Task.Delay(slowDelay);
            break;
    }
    if (request.Value <= 0 || string.IsNullOrWhiteSpace(request.Code)) return Results.BadRequest();
    return Results.Ok(new { accepted = true, reference = Guid.NewGuid().ToString("N") });
});
app.Run();

record ProviderRequest(decimal Value, string Code);
