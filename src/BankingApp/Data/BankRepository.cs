using BankingApp.Domain;
using BankingApp.Errors;
using Npgsql;

namespace BankingApp.Data;

// ================ Aqui se aplico SOLID S: el repositorio solo se ocupa de persistencia SQL ================
// Los errores de PostgreSQL con significado de negocio (correo duplicado) se traducen aqui; el resto
// (conexion caida, timeouts) sube sin capturar hasta el manejador global, que responde 503 sin exponer SQL.
public sealed class BankRepository(NpgsqlDataSource source, ILogger<BankRepository> logger)
    : ICustomerRepository, IBankQueries, ITransferRepository
{
    public async Task<List<Dictionary<string, object?>>> QueryRowsAsync(string sql, params object[] parameters)
    {
        await using var cmd = source.CreateCommand(sql);
        foreach (var parameter in parameters) cmd.Parameters.Add(new NpgsqlParameter { Value = parameter });
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    public async Task<object> QueryAsync(string sql, params object[] parameters) => await QueryRowsAsync(sql, parameters);

    public Task<object> ListAsync() => QueryAsync("SELECT customer_id,first_name,last_name,email,city,is_deleted FROM customer WHERE NOT is_deleted ORDER BY customer_id");
    public Task<object> AccountsAsync() => QueryAsync("SELECT a.account_id,a.account_number,a.customer_id,concat(c.first_name,' ',c.last_name) customer,a.balance,a.status FROM account a JOIN customer c USING(customer_id) ORDER BY a.account_id");
    public Task<object> TransactionsAsync() => QueryAsync("SELECT t.transaction_id,t.account_id,t.destination_account_id,t.transaction_type,t.amount,t.transaction_time,t.description FROM bank_transaction t ORDER BY transaction_id DESC LIMIT 100");
    public Task<object> LoansAsync() => QueryAsync("SELECT l.loan_id,l.customer_id,l.loan_amount,l.remaining_balance,l.status,COUNT(p.payment_id) payments FROM loan l LEFT JOIN loan_payment p USING(loan_id) GROUP BY l.loan_id ORDER BY l.loan_id");
    public Task<object> DashboardAsync() => QueryAsync("SELECT (SELECT count(*) FROM customer WHERE NOT is_deleted) customers,(SELECT count(*) FROM account) accounts,(SELECT sum(balance) FROM account) total_balance,(SELECT count(*) FROM bank_transaction) transactions");

    // ================ Aqui se aplico 404: recurso inexistente con excepcion propia ================
    public async Task<object> GetAsync(int id)
    {
        var rows = await QueryRowsAsync("SELECT customer_id,first_name,last_name,email,city,is_deleted FROM customer WHERE customer_id=$1 AND NOT is_deleted", id);
        return rows.Count > 0 ? rows[0] : throw new NotFoundException("CUSTOMER_NOT_FOUND", $"No existe un cliente activo con id {id}.");
    }

    public async Task<object> AccountAsync(int id)
    {
        var rows = await QueryRowsAsync("SELECT a.account_id,a.account_number,a.customer_id,concat(c.first_name,' ',c.last_name) customer,a.balance,a.status FROM account a JOIN customer c USING(customer_id) WHERE a.account_id=$1", id);
        return rows.Count > 0 ? rows[0] : throw new NotFoundException("ACCOUNT_NOT_FOUND", $"No existe la cuenta con id {id}.");
    }

    // ================ Aqui se aplico Prueba 1: violacion UNIQUE (23505) traducida a 409 sin SQL ================
    public async Task<int> CreateAsync(CustomerInput input)
    {
        try
        {
            await using var cmd = source.CreateCommand("INSERT INTO customer(first_name,last_name,email,city) VALUES($1,$2,$3,$4) RETURNING customer_id");
            AddCustomerParameters(cmd, input);
            return (int)(await cmd.ExecuteScalarAsync())!;
        }
        catch (PostgresException ex) when (IsDuplicateEmail(ex))
        {
            throw DuplicateEmail(ex);
        }
    }

    public async Task UpdateAsync(int id, CustomerInput input)
    {
        int affected;
        try
        {
            await using var cmd = source.CreateCommand("UPDATE customer SET first_name=$1,last_name=$2,email=$3,city=$4 WHERE customer_id=$5 AND NOT is_deleted");
            AddCustomerParameters(cmd, input); cmd.Parameters.AddWithValue(id);
            affected = await cmd.ExecuteNonQueryAsync();
        }
        catch (PostgresException ex) when (IsDuplicateEmail(ex))
        {
            throw DuplicateEmail(ex);
        }
        if (affected == 0) throw new NotFoundException("CUSTOMER_NOT_FOUND", $"No existe un cliente activo con id {id}.");
    }

    public async Task DeleteAsync(int id)
    {
        // Borrado logico preserva las relaciones y el historial bancario.
        await using var cmd = source.CreateCommand("UPDATE customer SET is_deleted=TRUE WHERE customer_id=$1 AND NOT is_deleted");
        cmd.Parameters.AddWithValue(id);
        if (await cmd.ExecuteNonQueryAsync() == 0) throw new NotFoundException("CUSTOMER_NOT_FOUND", $"No existe un cliente activo con id {id}.");
    }

    private static bool IsDuplicateEmail(PostgresException ex) =>
        ex.SqlState == "23505" && (ex.ConstraintName ?? "").Contains("email", StringComparison.OrdinalIgnoreCase);

    private static BusinessConflictException DuplicateEmail(PostgresException ex) =>
        new("DUPLICATE_EMAIL", "Ya existe un cliente registrado con ese correo electronico.",
            $"SqlState={ex.SqlState}; Constraint={ex.ConstraintName}; Table={ex.TableName}", ex);

    private static void AddCustomerParameters(NpgsqlCommand cmd, CustomerInput input)
    {
        cmd.Parameters.AddWithValue(input.FirstName.Trim()); cmd.Parameters.AddWithValue(input.LastName.Trim());
        cmd.Parameters.AddWithValue(input.Email.Trim()); cmd.Parameters.AddWithValue(input.City.Trim());
    }

    // ================ Aqui se aplico Recuperacion ante conflictos de concurrencia (40001 / 40P01) ================
    // Si PostgreSQL aborta por deadlock o serializacion, se reintenta la transaccion COMPLETA (maximo 3 veces).
    public async Task<long> ExecuteAsync(TransferRequest request)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ExecuteOnceAsync(request);
            }
            catch (PostgresException ex) when (ex.SqlState is "40001" or "40P01" && attempt < maxAttempts)
            {
                logger.LogWarning("CONCURRENCIA: SqlState {SqlState} en intento {Attempt}/{Max}; se reintenta la transaccion completa",
                    ex.SqlState, attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt));
            }
        }
    }

    private async Task<long> ExecuteOnceAsync(TransferRequest request)
    {
        await using var connection = await source.OpenConnectionAsync();
        // ================ Aqui se aplico ACID: transaccion real en una sola conexion ================
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        try
        {
            // ================ Aqui se aplico Aislamiento: bloqueo FOR UPDATE en orden de ID ================
            await using var select = new NpgsqlCommand("SELECT account_id,balance,status FROM account WHERE account_id IN ($1,$2) ORDER BY account_id FOR UPDATE", connection, transaction);
            select.Parameters.AddWithValue(request.FromAccountId); select.Parameters.AddWithValue(request.ToAccountId);
            var accounts = new Dictionary<int, (decimal Balance, string Status)>();
            await using (var reader = await select.ExecuteReaderAsync())
                while (await reader.ReadAsync()) accounts[reader.GetInt32(0)] = (reader.GetDecimal(1), reader.GetString(2));

            // ================ Aqui se aplico Reglas de negocio: 404 si no existe, 409 si el estado lo impide ================
            foreach (var id in new[] { request.FromAccountId, request.ToAccountId })
                if (!accounts.ContainsKey(id)) throw new NotFoundException("ACCOUNT_NOT_FOUND", $"La cuenta {id} no existe.");
            foreach (var (id, account) in accounts)
                if (account.Status != "Active")
                    throw new BusinessConflictException("ACCOUNT_NOT_ACTIVE", $"La cuenta {id} esta en estado {account.Status} y no admite transferencias.");
            var available = accounts[request.FromAccountId].Balance;
            if (available < request.Amount)
                throw new BusinessConflictException("INSUFFICIENT_FUNDS", "Saldo insuficiente en la cuenta de origen; la transferencia fue rechazada.",
                    $"Cuenta={request.FromAccountId}; Saldo={available}; Monto={request.Amount}");

            await using var debit = new NpgsqlCommand("UPDATE account SET balance=balance-$1 WHERE account_id=$2", connection, transaction);
            debit.Parameters.AddWithValue(request.Amount); debit.Parameters.AddWithValue(request.FromAccountId);
            await debit.ExecuteNonQueryAsync();

            // ================ Aqui se demostro Atomicidad: error inesperado despues del debito -> ROLLBACK ================
            if (request.SimulateError) throw new InvalidOperationException("Fallo simulado despues del debito (prueba de atomicidad)");

            await using var credit = new NpgsqlCommand("UPDATE account SET balance=balance+$1 WHERE account_id=$2", connection, transaction);
            credit.Parameters.AddWithValue(request.Amount); credit.Parameters.AddWithValue(request.ToAccountId);
            await credit.ExecuteNonQueryAsync();

            // SimulateConstraintViolation: referencia a una cuenta inexistente -> PostgreSQL rechaza la FK (23503).
            var destination = request.SimulateConstraintViolation ? -1 : request.ToAccountId;
            await using var insert = new NpgsqlCommand("INSERT INTO bank_transaction(account_id,transaction_type,amount,destination_account_id,description) VALUES($1,'Transfer',$2,$3,'Transferencia desde Banking U2') RETURNING transaction_id", connection, transaction);
            insert.Parameters.AddWithValue(request.FromAccountId); insert.Parameters.AddWithValue(request.Amount); insert.Parameters.AddWithValue(destination);
            var transactionId = (long)(await insert.ExecuteScalarAsync())!;

            // ================ Aqui se aplico Durabilidad: COMMIT y volumen persistente de PostgreSQL ================
            await transaction.CommitAsync();
            logger.LogInformation("COMMIT transferencia {Id}; origen {From}, destino {To}, monto {Amount}",
                transactionId, request.FromAccountId, request.ToAccountId, request.Amount);
            return transactionId;
        }
        catch (Exception ex)
        {
            // ================ Aqui se aplico Conservacion de la consistencia: toda excepcion provoca ROLLBACK ================
            await RollbackSafelyAsync(transaction, ex);
            // Errores conocidos (negocio, PostgreSQL) conservan su clasificacion; lo inesperado se envuelve
            // para indicar al cliente que la operacion fue revertida, sin revelar la causa interna.
            if (ex is AppException or NpgsqlException) throw;
            throw new TransactionAbortedException(ex);
        }
    }

    private async Task RollbackSafelyAsync(NpgsqlTransaction transaction, Exception cause)
    {
        try
        {
            await transaction.RollbackAsync();
            logger.LogWarning("ROLLBACK ejecutado por {ExceptionType}: ningun saldo ni movimiento parcial se conserva", cause.GetType().Name);
        }
        catch (Exception rollbackError)
        {
            // Si la conexion se perdio, PostgreSQL descarta la transaccion no confirmada al cerrar la sesion.
            logger.LogError(rollbackError, "No se pudo ejecutar ROLLBACK explicito tras {ExceptionType}; PostgreSQL revierte la transaccion abierta al cerrar la conexion",
                cause.GetType().Name);
        }
    }
}
