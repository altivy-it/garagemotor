using GarageMotor.Api.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace GarageMotor.Api.Operations;

/// <summary>
/// Pausa de escrita para o snapshot de backup (T064). Toda mutação da API e cada passada dos workers entram pelo
/// gate; enquanto a pausa está ativa, mutações recebem 503 com Retry-After e os workers esperam. A confirmação só é
/// gravada depois que as escritas em curso terminam (drenagem), então o snapshot seguinte é consistente com o volume.
/// </summary>
public sealed class MaintenanceGate
{
    private int inFlight;
    private volatile bool blocking;

    public bool IsBlocking => blocking;

    public int InFlight => Volatile.Read(ref inFlight);

    /// <summary>Entra numa escrita; false (sem efeito) quando a pausa está ativa.</summary>
    public bool TryEnter()
    {
        Interlocked.Increment(ref inFlight);
        if (blocking)
        {
            Interlocked.Decrement(ref inFlight);
            return false;
        }

        return true;
    }

    public void Exit() => Interlocked.Decrement(ref inFlight);

    public void Block() => blocking = true;

    public void Release() => blocking = false;

    /// <summary>Espera as escritas em curso terminarem; false se o prazo acabar antes.</summary>
    public async Task<bool> DrainAsync(TimeSpan timeout, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var deadline = timeProvider.GetUtcNow() + timeout;
        while (InFlight > 0)
        {
            if (timeProvider.GetUtcNow() >= deadline)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken);
        }

        return true;
    }
}

/// <summary>Bloqueia mutações da API durante a pausa; login e logout continuam (sessões não entram no backup).</summary>
public sealed class MaintenanceGateMiddleware(RequestDelegate next, MaintenanceGate gate)
{
    public const int RetryAfterSeconds = 30;

    public static readonly (string Type, string Title, string Detail) Paused = (
        "urn:garagemotor:problem:maintenance",
        "Manutenção em andamento",
        "As gravações estão pausadas por alguns instantes para uma cópia de segurança. Tente novamente em seguida.");

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!ApiConventions.IsApiRequest(context) || HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) ||
            HttpMethods.IsOptions(context.Request.Method) || context.Request.Path.Equals(ApiConventions.BasePath + "/sessions", StringComparison.Ordinal))
        {
            await next(context);
            return;
        }

        if (!gate.TryEnter())
        {
            context.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await ProblemResponses.Create(context, StatusCodes.Status503ServiceUnavailable, Paused.Type, Paused.Title, Paused.Detail).ExecuteAsync(context);
            return;
        }

        try
        {
            await next(context);
        }
        finally
        {
            gate.Exit();
        }
    }
}

/// <summary>
/// Acompanha `garagemotor_ops.maintenance`: com um pedido de pausa, bloqueia, drena e confirma com o mesmo token; sem
/// pedido, libera. Usa a role de migrations, dona do controle operacional. Assume uma instância da API por banco.
/// </summary>
public sealed class MaintenanceMonitor(NpgsqlDataSource migrationDataSource, MaintenanceGate gate, TimeProvider timeProvider, ILogger<MaintenanceMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(60);

    private static readonly Action<ILogger, string, Exception?> LogFailure = LoggerMessage.Define<string>(
        LogLevel.Warning,
        new EventId(5400, "MaintenanceMonitorFailed"),
        "Maintenance monitor failed: {ExceptionType}.");

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await migrationDataSource.OpenConnectionAsync(cancellationToken);
        await using var read = new NpgsqlCommand("SELECT requested_token, acknowledged_token FROM garagemotor_ops.maintenance", connection);
        Guid? requested = null;
        Guid? acknowledged = null;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                requested = reader.IsDBNull(0) ? null : reader.GetGuid(0);
                acknowledged = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            }
        }

        if (requested is null)
        {
            gate.Release();
            return;
        }

        gate.Block();
        if (acknowledged == requested || !await gate.DrainAsync(DrainTimeout, timeProvider, cancellationToken))
        {
            return;
        }

        await using var acknowledge = new NpgsqlCommand(
            "UPDATE garagemotor_ops.maintenance SET acknowledged_token = @token, acknowledged_utc = clock_timestamp() WHERE requested_token = @token",
            connection);
        acknowledge.Parameters.AddWithValue("token", requested.Value);
        await acknowledge.ExecuteNonQueryAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                LogFailure(logger, exception.GetType().Name, null);
            }

            try
            {
                await Task.Delay(PollInterval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
