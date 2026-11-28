namespace BankingApp.Errors;

// ================ Aqui se aplico Trazabilidad: identificador unico por solicitud ================
// El mismo requestId aparece en la cabecera X-Request-Id, en el cuerpo de error y en TODOS los logs
// de la solicitud (scope de logging), de modo que una respuesta se puede relacionar con su fallo registrado.
public sealed class RequestIdMiddleware(RequestDelegate next, ILogger<RequestIdMiddleware> logger)
{
    public const string HeaderName = "X-Request-Id";
    private const string ItemKey = "RequestId";

    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers[HeaderName].ToString();
        var requestId = IsValid(incoming) ? incoming : "req-" + Guid.NewGuid().ToString("N")[..16];
        context.Items[ItemKey] = requestId;
        context.TraceIdentifier = requestId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = requestId;
            return Task.CompletedTask;
        });

        using (logger.BeginScope("RequestId:{RequestId} Operacion:{Method} {Path}",
                   requestId, context.Request.Method, context.Request.Path.Value))
        {
            await next(context);
        }
    }

    public static string Get(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) && value is string id ? id : context.TraceIdentifier;

    // Solo se acepta un identificador entrante corto y alfanumerico (evita inyeccion en logs).
    private static bool IsValid(string value) =>
        value.Length is >= 8 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
