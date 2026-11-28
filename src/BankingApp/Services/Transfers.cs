using BankingApp.Domain;
using BankingApp.Errors;

namespace BankingApp.Services;

// ================ Aqui se aplico SOLID D: negocio depende de contratos, no de PostgreSQL o HTTP ================
// El formato de la solicitud ya fue validado en la capa API (InputValidator). Aqui se coordina el flujo:
// autorizacion externa -> transaccion PostgreSQL -> observadores. No hay try/catch que oculte errores:
// cada excepcion sube con su significado hasta el manejador global.
public sealed class TransferService(ITransferRepository repository, ITransferAuthorizer authorizer,
    IEnumerable<ITransferObserver> observers, ILogger<TransferService> logger) : ITransferService
{
    public async Task<TransferResult> TransferAsync(TransferRequest request, string actor)
    {
        // Servicio externo solo valida: NO realiza movimientos monetarios fuera de PostgreSQL.
        // Si falla (502/503/504) la transaccion ni siquiera se inicia.
        await authorizer.AuthorizeAsync(request);
        var id = await repository.ExecuteAsync(request);
        var transfer = new TransferEvent(id, request.FromAccountId, request.ToAccountId, request.Amount);
        var results = new List<string>();
        // ================ Aqui se aplico Observer y SOLID O: agregar observadores sin cambiar el flujo ================
        // Se publica DESPUES de COMMIT: un fallo al notificar no revierte ni repite el dinero, por eso es el
        // unico lugar donde se captura una excepcion sin relanzarla (se registra y se informa como advertencia).
        foreach (var observer in observers)
        {
            try { results.Add(await observer.OnConfirmedAsync(transfer)); }
            catch (Exception ex)
            {
                logger.LogError(ex, "Observer {Observer} fallo para transferencia confirmada {Id}", observer.GetType().Name, id);
                results.Add("Advertencia: un observador fallo; la transferencia ya esta confirmada");
            }
        }
        return new(id, "COMMIT", results);
    }
}

// ================ Aqui se aplico Proxy: cliente HTTP -> TransferProxy -> TransferService real ================
public sealed class TransferProxy(TransferService realService, ILogger<TransferProxy> logger) : ITransferService
{
    public Task<TransferResult> TransferAsync(TransferRequest request, string actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 80)
            throw new ValidationException(
                new Dictionary<string, string[]> { ["X-Operator"] = ["Identifique al operador en la cabecera X-Operator (1 a 80 caracteres)."] },
                "Identifique al operador (1 a 80 caracteres).");
        logger.LogInformation("PROXY: operador {Actor}, fecha {Date}, cuenta {Account}", actor, DateTimeOffset.UtcNow, request.FromAccountId);
        return realService.TransferAsync(request, actor);
    }
}

// ================ Aqui se aplico SOLID L: ambos observadores cumplen el mismo contrato intercambiable ================
public sealed class AuditObserver(ILogger<AuditObserver> logger) : ITransferObserver
{
    public Task<string> OnConfirmedAsync(TransferEvent transfer)
    {
        logger.LogInformation("OBSERVER AUDITORIA: transferencia {Id}, monto {Amount}", transfer.TransactionId, transfer.Amount);
        return Task.FromResult($"Auditoria: movimiento #{transfer.TransactionId} registrado en logs");
    }
}
public sealed class NotificationObserver(ILogger<NotificationObserver> logger) : ITransferObserver
{
    public Task<string> OnConfirmedAsync(TransferEvent transfer)
    {
        logger.LogInformation("OBSERVER NOTIFICACION: cuenta {Account} recibio {Amount}", transfer.ToAccountId, transfer.Amount);
        return Task.FromResult($"Notificacion: cuenta {transfer.ToAccountId} recibio {transfer.Amount:0.00}");
    }
}
