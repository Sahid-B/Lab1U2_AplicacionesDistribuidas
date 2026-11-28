namespace BankingApp.Errors;

// ================ Aqui se aplico Errores con significado: excepciones propias por categoria ================
// Cada excepcion conoce su codigo HTTP, un codigo funcional estable y un mensaje SEGURO para el cliente.
// TechnicalDetail solo se escribe en los registros internos; nunca se envia en la respuesta.
public abstract class AppException : Exception
{
    protected AppException(int status, string code, string message, string? technicalDetail = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        TechnicalDetail = technicalDetail;
    }

    public int Status { get; }
    public string Code { get; }
    public string? TechnicalDetail { get; }
}

// 400: datos de entrada invalidos, con el detalle de cada campo incorrecto.
public sealed class ValidationException : AppException
{
    public ValidationException(IDictionary<string, string[]> errors, string? message = null)
        : base(400, "VALIDATION_ERROR",
            message ?? "Los datos enviados no son validos. Revise el detalle de cada campo.",
            string.Join("; ", errors.Select(e => $"{e.Key}: {string.Join(", ", e.Value)}")))
    {
        Errors = errors;
    }

    public IDictionary<string, string[]> Errors { get; }
}

// 404: recurso inexistente (cliente, cuenta).
public sealed class NotFoundException(string code, string message, string? technicalDetail = null)
    : AppException(404, code, message, technicalDetail);

// 409: la operacion es valida en formato pero incompatible con el estado actual (saldo, estado, duplicado).
public sealed class BusinessConflictException(string code, string message, string? technicalDetail = null, Exception? inner = null)
    : AppException(409, code, message, technicalDetail, inner);

// 500: fallo inesperado DENTRO de una transaccion; se informa que hubo ROLLBACK sin revelar la causa.
public sealed class TransactionAbortedException(Exception cause)
    : AppException(500, "TRANSACTION_ROLLED_BACK",
        "La operacion fallo despues de iniciar y fue revertida (ROLLBACK). No se aplico ningun cambio.",
        $"{cause.GetType().Name}: {cause.Message}", cause);

// ================ Aqui se aplico Tratamiento de dependencias: 502 / 503 / 504 ================
public abstract class DependencyException(int status, string code, string message, string? technicalDetail,
    Exception? inner, int? retryAfterSeconds = null)
    : AppException(status, code, message, technicalDetail, inner)
{
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

// 502: el proveedor respondio, pero con un error o con un contenido que no se puede interpretar.
public sealed class DependencyBadResponseException(string technicalDetail, Exception? inner = null)
    : DependencyException(502, "PROVIDER_BAD_RESPONSE",
        "El proveedor externo devolvio una respuesta invalida; la transferencia no se ejecuto.",
        technicalDetail, inner);

// 503: el proveedor no esta disponible (rechaza conexiones o responde 503).
public sealed class DependencyUnavailableException(string technicalDetail, Exception? inner = null)
    : DependencyException(503, "PROVIDER_UNAVAILABLE",
        "El proveedor externo no esta disponible temporalmente; la transferencia no se ejecuto.",
        technicalDetail, inner, 10);

// 504: el proveedor no respondio dentro del tiempo maximo configurado.
public sealed class DependencyTimeoutException(string technicalDetail, Exception? inner = null)
    : DependencyException(504, "PROVIDER_TIMEOUT",
        "El proveedor externo no respondio a tiempo; la transferencia no se ejecuto.",
        technicalDetail, inner);

// 503: el Circuit Breaker esta abierto y bloquea la llamada sin contactar al proveedor.
public sealed class CircuitOpenException(int retryAfterSeconds, string technicalDetail)
    : DependencyException(503, "CIRCUIT_OPEN",
        "Circuit Breaker OPEN: el proveedor externo esta en recuperacion y no se envio la solicitud. Intente mas tarde.",
        technicalDetail, null, retryAfterSeconds);
