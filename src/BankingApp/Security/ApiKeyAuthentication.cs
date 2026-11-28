using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using BankingApp.Errors;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace BankingApp.Security;

public static class ApiKeyDefaults
{
    public const string Scheme = "ApiKey";
    public const string HeaderName = "X-Api-Key";
}

public static class Roles
{
    public const string Administrador = "Administrador";
    public const string Operador = "Operador";
    public const string Auditor = "Auditor";
}

// Lectura: cualquier rol autenticado. Operacion: crear/editar clientes y transferir. Administracion: el resto.
public static class Policies
{
    public const string Lectura = "Lectura";
    public const string Operacion = "Operacion";
    public const string Administracion = "Administracion";
}

public sealed record ApiClient(string Name, string Role);

// ================ Aqui se aplico Proteccion de credenciales: claves leidas de variables de entorno ================
// Las claves NO estan en el codigo: las genera scripts/Preparar.ps1 en .env (excluido del ZIP y de git).
public sealed class ApiKeyStore
{
    private readonly List<(byte[] Key, ApiClient Client)> entries = [];

    public ApiKeyStore(IConfiguration configuration, ILogger<ApiKeyStore> logger)
    {
        foreach (var role in new[] { Roles.Administrador, Roles.Operador, Roles.Auditor })
        {
            var key = configuration[$"Security:ApiKeys:{role}"];
            if (string.IsNullOrWhiteSpace(key) || key.Length < 16)
            {
                logger.LogWarning("SEGURIDAD: no hay clave API valida (minimo 16 caracteres) para el rol {Role}; ese rol no podra autenticarse", role);
                continue;
            }
            entries.Add((Encoding.UTF8.GetBytes(key), new ApiClient(role.ToLowerInvariant(), role)));
        }
    }

    // Comparacion en tiempo constante para no filtrar informacion por tiempos de respuesta.
    public ApiClient? Find(string presented)
    {
        var bytes = Encoding.UTF8.GetBytes(presented);
        ApiClient? match = null;
        foreach (var (key, client) in entries)
            if (CryptographicOperations.FixedTimeEquals(key, bytes)) match = client;
        return match;
    }
}

public sealed class ApiKeyAuthenticationOptions : AuthenticationSchemeOptions { }

// ================ Aqui se aplico Autenticacion (401) y Autorizacion (403) con el esquema de ASP.NET Core ================
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<ApiKeyAuthenticationOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    ApiKeyStore store)
    : AuthenticationHandler<ApiKeyAuthenticationOptions>(options, loggerFactory, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var presented = Request.Headers[ApiKeyDefaults.HeaderName].ToString();
        if (string.IsNullOrWhiteSpace(presented)) return Task.FromResult(AuthenticateResult.NoResult());

        var client = store.Find(presented);
        if (client is null) return Task.FromResult(AuthenticateResult.Fail("Clave API invalida"));

        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, client.Name), new Claim(ClaimTypes.Role, client.Role) }, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    // 401: falta la credencial o no es valida -> se solicita autenticacion.
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var missing = string.IsNullOrWhiteSpace(Request.Headers[ApiKeyDefaults.HeaderName].ToString());
        var code = missing ? "AUTHENTICATION_REQUIRED" : "INVALID_CREDENTIALS";
        Logger.LogWarning("FALLO HTTP 401 {Code} | requestId={RequestId} | operacion={Method} {Path} | fecha={Timestamp:O}",
            code, RequestIdMiddleware.Get(Context), Request.Method, Request.Path.Value, DateTimeOffset.UtcNow);
        Response.Headers.WWWAuthenticate = $"{ApiKeyDefaults.Scheme} header=\"{ApiKeyDefaults.HeaderName}\"";
        await ErrorResponseWriter.WriteAsync(Context, ErrorResponseWriter.Create(Context, 401, code,
            missing
                ? "Se requiere autenticacion. Envie una clave API en la cabecera X-Api-Key."
                : "La clave API enviada no es valida."));
    }

    // 403: el usuario esta autenticado, pero su rol no permite la operacion.
    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        var role = Context.User.FindFirst(ClaimTypes.Role)?.Value ?? "desconocido";
        Logger.LogWarning("FALLO HTTP 403 FORBIDDEN | requestId={RequestId} | operacion={Method} {Path} | usuario={User} | rol={Role} | fecha={Timestamp:O}",
            RequestIdMiddleware.Get(Context), Request.Method, Request.Path.Value, Context.User.Identity?.Name, role, DateTimeOffset.UtcNow);
        await ErrorResponseWriter.WriteAsync(Context, ErrorResponseWriter.Create(Context, 403, "FORBIDDEN",
            $"El rol {role} no tiene permisos para realizar esta operacion."));
    }
}
