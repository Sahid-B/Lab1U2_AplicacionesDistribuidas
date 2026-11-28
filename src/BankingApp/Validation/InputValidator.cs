using System.Text.RegularExpressions;
using BankingApp.Domain;
using BankingApp.Errors;

namespace BankingApp.Validation;

// ================ Aqui se aplico Validacion de datos en la capa API (antes de tocar servicios o PostgreSQL) ================
// Comprueba obligatorios, tipos, rangos y formatos. Las reglas que dependen del ESTADO (saldo, existencia,
// cuenta activa) se comprueban en el servicio/repositorio, y PostgreSQL es la ultima linea de defensa.
public static partial class InputValidator
{
    public const decimal MaxTransferAmount = 100_000m;

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^\p{L}[\p{L} '\-\.]*$")]
    private static partial Regex NamePattern();

    public static void ValidateCustomer(CustomerInput? input)
    {
        if (input is null) throw Single("body", "Se requiere el cuerpo JSON del cliente.");
        var errors = new Dictionary<string, List<string>>();
        Text(errors, "firstName", input.FirstName, 50);
        Text(errors, "lastName", input.LastName, 50);
        Text(errors, "city", input.City, 60);

        var email = input.Email?.Trim();
        if (string.IsNullOrEmpty(email)) Add(errors, "email", "El correo es obligatorio.");
        else if (email.Length > 120) Add(errors, "email", "El correo admite maximo 120 caracteres.");
        else if (!EmailPattern().IsMatch(email)) Add(errors, "email", "El correo no tiene un formato valido (usuario@dominio.ext).");

        ThrowIfAny(errors);
    }

    public static void ValidateTransfer(TransferRequest? request)
    {
        if (request is null) throw Single("body", "Se requiere el cuerpo JSON de la transferencia.");
        var errors = new Dictionary<string, List<string>>();
        if (request.FromAccountId <= 0) Add(errors, "fromAccountId", "Debe ser un identificador de cuenta positivo.");
        if (request.ToAccountId <= 0) Add(errors, "toAccountId", "Debe ser un identificador de cuenta positivo.");
        if (request.FromAccountId > 0 && request.FromAccountId == request.ToAccountId)
            Add(errors, "toAccountId", "La cuenta destino debe ser diferente de la cuenta origen.");

        if (request.Amount <= 0) Add(errors, "amount", "El monto debe ser mayor que 0.");
        else if (request.Amount > MaxTransferAmount) Add(errors, "amount", $"El monto maximo por transferencia es {MaxTransferAmount:0.00}.");
        else if (decimal.Round(request.Amount, 2) != request.Amount) Add(errors, "amount", "El monto admite como maximo dos decimales.");

        if (request.SimulateError && request.SimulateConstraintViolation)
            Add(errors, "simulateError", "Seleccione solo un tipo de fallo simulado.");
        ThrowIfAny(errors);
    }

    public static void ValidateId(int id, string field)
    {
        if (id <= 0) throw Single(field, "Debe ser un identificador positivo.");
    }

    private static void Text(Dictionary<string, List<string>> errors, string field, string? value, int max)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) Add(errors, field, "El campo es obligatorio.");
        else if (text.Length > max) Add(errors, field, $"Admite maximo {max} caracteres.");
        else if (!NamePattern().IsMatch(text)) Add(errors, field, "Solo se permiten letras, espacios, punto, apostrofo o guion.");
    }

    private static void Add(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list)) errors[field] = list = [];
        list.Add(message);
    }

    private static void ThrowIfAny(Dictionary<string, List<string>> errors)
    {
        if (errors.Count > 0)
            throw new ValidationException(errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
    }

    private static ValidationException Single(string field, string message) =>
        new(new Dictionary<string, string[]> { [field] = [message] });
}
