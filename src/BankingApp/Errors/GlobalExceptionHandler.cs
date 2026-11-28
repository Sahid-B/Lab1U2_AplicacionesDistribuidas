using System.Globalization;
using Microsoft.AspNetCore.Diagnostics;

namespace BankingApp.Errors;

// ================ Aqui se aplico Manejo centralizado: IExceptionHandler de ASP.NET Core ================
// Los endpoints y servicios NO tienen try/catch repetidos: lanzan excepciones con significado y este
// unico punto las clasifica, registra el detalle tecnico y responde con el formato uniforme.
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var requestId = RequestIdMiddleware.Get(context);
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            logger.LogInformation("Solicitud {RequestId} cancelada por el cliente", requestId);
            return true;
        }

        var error = ExceptionClassifier.Classify(exception);

        // ================ Aqui se aplico Registro de fallos: operacion, fecha, tipo, requestId y detalle ================
        // La traza completa (stack trace) solo se registra para errores inesperados.
        var level = error.Status >= 500 ? LogLevel.Error : LogLevel.Warning;
        logger.Log(level, error.Unexpected ? exception : null,
            "FALLO HTTP {Status} {Code} | requestId={RequestId} | operacion={Method} {Path} | usuario={User} | tipo={ExceptionType} | fecha={Timestamp:O} | detalle={TechnicalDetail}",
            error.Status, error.Code, requestId, context.Request.Method, context.Request.Path.Value,
            context.User.Identity?.Name ?? "anonimo", exception.GetType().Name, DateTimeOffset.UtcNow,
            error.TechnicalDetail);

        if (error.RetryAfterSeconds is int seconds)
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        await ErrorResponseWriter.WriteAsync(context,
            ErrorResponseWriter.Create(context, error.Status, error.Code, error.Message, error.Errors),
            cancellationToken);
        return true;
    }
}
