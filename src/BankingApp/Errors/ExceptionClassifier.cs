using Npgsql;

namespace BankingApp.Errors;

public sealed record ClassifiedError(
    int Status,
    string Code,
    string Message,
    string? TechnicalDetail,
    bool Unexpected,
    IDictionary<string, string[]>? Errors = null,
    int? RetryAfterSeconds = null);

// ================ Aqui se aplico Clasificacion de errores: cada excepcion -> codigo HTTP correcto ================
// Evita convertir indiscriminadamente todo en HTTP 500. Solo lo verdaderamente inesperado es 500.
public static class ExceptionClassifier
{
    private const string DatabaseUnavailable =
        "La base de datos no esta disponible temporalmente. Intente nuevamente en unos segundos.";

    public static ClassifiedError Classify(Exception exception) => exception switch
    {
        ValidationException v => new ClassifiedError(v.Status, v.Code, v.Message, v.TechnicalDetail, false, v.Errors),
        DependencyException d => new ClassifiedError(d.Status, d.Code, d.Message, Detail(d), false,
            RetryAfterSeconds: d.RetryAfterSeconds),
        TransactionAbortedException t => new ClassifiedError(t.Status, t.Code, t.Message, t.TechnicalDetail, true),
        AppException a => new ClassifiedError(a.Status, a.Code, a.Message, Detail(a), false),

        // JSON mal formado, tipos incorrectos o cuerpo ausente (lo lanza ASP.NET Core al enlazar parametros).
        BadHttpRequestException b when b.StatusCode == StatusCodes.Status415UnsupportedMediaType =>
            new ClassifiedError(415, "UNSUPPORTED_MEDIA_TYPE", "Envie el cuerpo con Content-Type application/json.",
                b.Message, false),
        BadHttpRequestException b => new ClassifiedError(400, "MALFORMED_REQUEST",
            "El cuerpo de la solicitud no es JSON valido, falta o tiene tipos de datos incorrectos.",
            b.InnerException?.Message ?? b.Message, false),

        // PostgresException hereda de NpgsqlException: debe evaluarse primero.
        PostgresException pg => FromPostgres(pg),
        NpgsqlException npg => new ClassifiedError(503, "DATABASE_UNAVAILABLE", DatabaseUnavailable,
            $"{npg.GetType().Name} ({npg.InnerException?.GetType().Name}): {npg.InnerException?.Message ?? npg.Message}", false,
            RetryAfterSeconds: 5),

        // Respaldo para llamadas HTTP a dependencias que no pasaron por el Adapter.
        HttpRequestException h when h.StatusCode is null => new ClassifiedError(503, "DEPENDENCY_UNAVAILABLE",
            "Un servicio dependiente no esta disponible temporalmente.", h.Message, false),
        HttpRequestException h => new ClassifiedError(502, "BAD_GATEWAY",
            "Un servicio dependiente respondio con un error.", $"HTTP {(int)h.StatusCode!.Value}: {h.Message}", false),
        TaskCanceledException or TimeoutException => new ClassifiedError(504, "DEPENDENCY_TIMEOUT",
            "Un servicio dependiente no respondio a tiempo.", exception.Message, false),

        // Cualquier otra cosa es un error de programacion: respuesta generica, detalle solo en el log.
        _ => new ClassifiedError(500, "INTERNAL_ERROR",
            "Ocurrio un error interno inesperado. Conserve el requestId para consultar el registro tecnico.",
            $"{exception.GetType().FullName}: {exception.Message}", true)
    };

    private static string? Detail(AppException exception) =>
        exception.TechnicalDetail ?? exception.InnerException?.Message;

    // ================ Aqui se aplico Traduccion de errores PostgreSQL sin exponer el SQL original ================
    private static ClassifiedError FromPostgres(PostgresException pg)
    {
        var detail = $"SqlState={pg.SqlState}; Constraint={pg.ConstraintName}; Table={pg.TableName}; {pg.MessageText}";
        return pg.SqlState switch
        {
            "23505" => new ClassifiedError(409, "DUPLICATE_RESOURCE",
                "Ya existe un registro con esos datos unicos.", detail, false),
            "23503" => new ClassifiedError(409, "REFERENCE_CONFLICT",
                "La operacion hace referencia a un registro inexistente o que tiene dependencias.", detail, false),
            "23514" => new ClassifiedError(409, "CONSTRAINT_CONFLICT",
                "La operacion viola una regla de integridad de los datos.", detail, false),
            "23502" or "22001" or "22003" or "22P02" => new ClassifiedError(400, "DATA_INTEGRITY_ERROR",
                "Los datos no cumplen el formato o la longitud permitida.", detail, false),
            "40001" or "40P01" or "55P03" => new ClassifiedError(409, "CONCURRENCY_CONFLICT",
                "La operacion entro en conflicto con otra operacion simultanea. Intente nuevamente.", detail, false),
            "57014" => new ClassifiedError(503, "DATABASE_TIMEOUT",
                "La base de datos tardo demasiado en responder. Intente nuevamente.", detail, false),
            "53300" or "57P01" or "57P02" or "57P03" => new ClassifiedError(503, "DATABASE_UNAVAILABLE",
                DatabaseUnavailable, detail, false, RetryAfterSeconds: 5),
            _ when pg.SqlState.StartsWith("08", StringComparison.Ordinal) => new ClassifiedError(503,
                "DATABASE_UNAVAILABLE", DatabaseUnavailable, detail, false, RetryAfterSeconds: 5),
            _ => new ClassifiedError(500, "DATABASE_ERROR",
                "Ocurrio un error interno al procesar los datos. Conserve el requestId.", detail, true)
        };
    }
}
