using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;

namespace BankingApp.Errors;

// ================ Aqui se aplico Formato uniforme de respuestas de error ================
// Es lo UNICO que recibe el cliente: sin trazas, SQL, credenciales, cadenas de conexion ni rutas internas.
public sealed record ErrorResponse(
    int Status,
    string Code,
    string Message,
    string RequestId,
    DateTimeOffset Timestamp,
    string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IDictionary<string, string[]>? Errors = null);

public static class ErrorResponseWriter
{
    public static ErrorResponse Create(HttpContext context, int status, string code, string message,
        IDictionary<string, string[]>? errors = null) =>
        new(status, code, message, RequestIdMiddleware.Get(context), DateTimeOffset.UtcNow,
            context.Request.Path.Value ?? "/", errors);

    public static async Task WriteAsync(HttpContext context, ErrorResponse body, CancellationToken cancellationToken = default)
    {
        // Si ya se enviaron cabeceras no se puede cambiar la respuesta; el fallo queda en el log.
        if (context.Response.HasStarted) return;
        context.Response.StatusCode = body.Status;
        context.Response.Headers[RequestIdMiddleware.HeaderName] = body.RequestId;
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(body, cancellationToken);
    }

    // Respuestas vacias generadas por el framework (ruta inexistente 404, metodo no permitido 405...).
    public static Task WriteStatusCodePageAsync(StatusCodeContext statusContext)
    {
        var http = statusContext.HttpContext;
        var status = http.Response.StatusCode;
        var (code, message) = status switch
        {
            404 => ("ROUTE_NOT_FOUND", "La ruta solicitada no existe."),
            405 => ("METHOD_NOT_ALLOWED", "El metodo HTTP no esta permitido para esta ruta."),
            415 => ("UNSUPPORTED_MEDIA_TYPE", "Envie el cuerpo con Content-Type application/json."),
            _ => ("HTTP_ERROR", "La solicitud no pudo procesarse.")
        };
        return WriteAsync(http, Create(http, status, code, message));
    }
}
