using System.Net;
using System.Text.Json;
using BankingApp.Domain;
using BankingApp.Errors;

namespace BankingApp.Services;

// ================ Aqui se aplico Circuit Breaker: CLOSED -> OPEN -> HALF-OPEN -> CLOSED ================
// Singleton: el estado se comparte entre solicitudes. Solo pasa una llamada de prueba en HALF-OPEN.
// Cuenta como fallo cualquier DependencyException (502, 503, 504) y la vuelve a lanzar SIN cambiar su tipo,
// para que el manejador global responda el codigo correcto. Con el circuito abierto lanza CircuitOpenException (503).
public sealed class CircuitBreaker(ILogger<CircuitBreaker> logger, IConfiguration configuration)
{
    private readonly int threshold = configuration.GetValue("CircuitBreaker:FailureThreshold", 3);
    private readonly int cooldownSeconds = configuration.GetValue("CircuitBreaker:CooldownSeconds", 10);
    private readonly object gate = new();
    private int failures;
    private string state = "CLOSED";
    private DateTimeOffset? retryAt;
    private bool probing;
    private int generation;
    private string? lastFailure;
    private readonly List<string> history = [];

    public object Snapshot()
    {
        lock (gate) return new { state, failures, retryAt, lastFailure, history = history.ToArray(), threshold, cooldownSeconds };
    }

    public void Reset()
    {
        lock (gate)
        {
            failures = 0; probing = false; retryAt = null; lastFailure = null;
            if (state != "CLOSED") Transition("CLOSED");
        }
    }

    private void Transition(string next)
    {
        var entry = $"{DateTimeOffset.UtcNow:HH:mm:ss} {state} -> {next}";
        history.Add(entry); if (history.Count > 30) history.RemoveAt(0);
        logger.LogWarning("CIRCUIT BREAKER: {Transition}", entry); state = next; generation++;
    }

    public async Task ExecuteAsync(Func<Task> action)
    {
        int attemptGeneration;
        lock (gate)
        {
            if (state == "OPEN")
            {
                if (retryAt is { } until && DateTimeOffset.UtcNow < until)
                {
                    var wait = Math.Max(1, (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds));
                    throw new CircuitOpenException(wait, $"Circuito OPEN hasta {until:HH:mm:ss}; solicitud bloqueada sin llamar al proveedor");
                }
                Transition("HALF-OPEN");
            }
            if (state == "HALF-OPEN")
            {
                if (probing) throw new CircuitOpenException(1, "Circuito HALF-OPEN: ya existe una llamada de prueba en curso");
                probing = true;
            }
            attemptGeneration = generation;
        }

        try
        {
            await action();
            lock (gate)
            {
                // Una llamada previa en vuelo no debe cerrar un circuito que otra acaba de abrir.
                if (generation == attemptGeneration)
                {
                    if (state == "HALF-OPEN") { failures = 0; probing = false; retryAt = null; Transition("CLOSED"); }
                    else if (state == "CLOSED") failures = 0;
                }
            }
        }
        catch (DependencyException ex) when (ex is not CircuitOpenException)
        {
            RecordFailure(attemptGeneration, ex);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Respaldo: si una llamada no fue traducida por el Adapter, se clasifica aqui.
            DependencyException translated = ex is TaskCanceledException
                ? new DependencyTimeoutException("Tiempo de espera agotado", ex)
                : new DependencyUnavailableException(ex.Message, ex);
            RecordFailure(attemptGeneration, translated);
            throw translated;
        }
        catch
        {
            // Error ajeno al proveedor (p. ej. de programacion): no cuenta como fallo, pero libera la prueba HALF-OPEN.
            lock (gate) { if (generation == attemptGeneration && state == "HALF-OPEN") probing = false; }
            throw;
        }
    }

    private void RecordFailure(int attemptGeneration, DependencyException ex)
    {
        lock (gate)
        {
            if (generation != attemptGeneration) return;
            failures++;
            lastFailure = $"{DateTimeOffset.UtcNow:HH:mm:ss} {ex.Status} {ex.Code}";
            logger.LogWarning("CIRCUIT BREAKER: fallo {Failures}/{Threshold} del proveedor ({Status} {Code}) en estado {State}",
                failures, threshold, ex.Status, ex.Code, state);
            if (state == "HALF-OPEN" || state == "CLOSED" && failures >= threshold)
            {
                probing = false; retryAt = DateTimeOffset.UtcNow.AddSeconds(cooldownSeconds); Transition("OPEN");
            }
        }
    }
}

// ================ Aqui se aplico Adapter: AuthorizeAsync -> executeTransaction(value, code) ================
// Ademas traduce cada tipo de fallo del proveedor a una excepcion con significado:
//   sin conexion / 503 -> 503 | error HTTP o respuesta invalida -> 502 | sin respuesta a tiempo -> 504
public sealed record ProviderResponse(bool? Accepted, string? Reference);

public sealed class ProviderAdapter(IHttpClientFactory clients, CircuitBreaker circuit, ILogger<ProviderAdapter> logger) : ITransferAuthorizer
{

    public Task AuthorizeAsync(TransferRequest request) => circuit.ExecuteAsync(async () =>
    {
        logger.LogInformation("ADAPTER: transforma Amount -> value y cuentas -> code");
        var client = clients.CreateClient("provider");
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync("executeTransaction",
                new { value = request.Amount, code = $"{request.FromAccountId}:{request.ToAccountId}" });
        }
        catch (TaskCanceledException ex)
        {
            throw new DependencyTimeoutException($"Sin respuesta del proveedor en {client.Timeout.TotalSeconds:0} s", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new DependencyUnavailableException($"No se pudo conectar con el proveedor ({ex.HttpRequestError}): {ex.Message}", ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
                throw new DependencyUnavailableException($"El proveedor respondio HTTP {status}");
            if (response.StatusCode == HttpStatusCode.GatewayTimeout)
                throw new DependencyTimeoutException($"El proveedor respondio HTTP {status}");
            if (!response.IsSuccessStatusCode)
                throw new DependencyBadResponseException($"El proveedor respondio HTTP {status}");

            ProviderResponse? body;
            try
            {
                body = await response.Content.ReadFromJsonAsync<ProviderResponse>();
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "desconocido";
                throw new DependencyBadResponseException($"Respuesta HTTP {status} no es JSON valido (Content-Type {mediaType})", ex);
            }
            if (body is null || body.Accepted != true || string.IsNullOrWhiteSpace(body.Reference))
                throw new DependencyBadResponseException($"Respuesta HTTP {status} sin campos accepted=true y reference");

            logger.LogInformation("ADAPTER: proveedor autorizo la operacion con referencia {Reference}", body.Reference);
        }
    });
}
