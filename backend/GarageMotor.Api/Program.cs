using GarageMotor.Api.Charging;
using GarageMotor.Api.Documents;
using GarageMotor.Api.Expenses;
using GarageMotor.Api.Fuel;
using GarageMotor.Api.Garages;
using GarageMotor.Api.Identity;
using GarageMotor.Api.Infrastructure;
using GarageMotor.Api.Maintenance;
using GarageMotor.Api.Operations;
using GarageMotor.Api.Search;
using GarageMotor.Api.Vehicles;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

var logUnhandledRequest = LoggerMessage.Define<string, string>(
    LogLevel.Error,
    new EventId(5000, "UnhandledHttpRequest"),
    "Unhandled HTTP request failed: {ExceptionType}; trace {TraceId}.");
// Ferramenta operacional (backup, restauração, retenção) executada pelos scripts em container; não sobe a API.
if (args.Length > 0 && args[0] == "ops")
{
    return await GarageMotor.Api.Operations.Backup.OperationsCommand.RunAsync(args[1..]);
}

var builder = WebApplication.CreateBuilder(args);
var runtimeConnectionString = builder.Configuration.GetConnectionString("GarageMotor");
var migrationConnectionString = builder.Configuration.GetConnectionString("GarageMotorMigrations");
if (string.IsNullOrWhiteSpace(runtimeConnectionString) || string.IsNullOrWhiteSpace(migrationConnectionString))
{
    throw new InvalidOperationException("Runtime and migration database credentials must be configured externally.");
}

builder.Services.AddSingleton(new Database(runtimeConnectionString));
builder.Services.AddSingleton(IdentityStoreFactory.Create);
builder.Services.AddSingleton<RecoveryAttemptStore>();
builder.Services.AddSingleton<OperationStore>();
builder.Services.AddSingleton<AuditStore>();
builder.Services.AddSingleton<GarageStore>();
builder.Services.AddSingleton<VehicleStore>();
builder.Services.AddSingleton<ExpenseStore>();
builder.Services.AddSingleton<FuelStore>();
builder.Services.AddSingleton<ElectricChargeStore>();
builder.Services.AddSingleton<MaintenanceStore>();
builder.Services.AddSingleton<ReminderService>();
builder.Services.AddSingleton<SummaryService>();
builder.Services.AddSingleton<SearchStore>();
// Comprovantes: volume privado obrigatório, fora da raiz web; o caminho nunca chega ao cliente.
var attachmentsPath = builder.Configuration["Storage:AttachmentsPath"];
if (string.IsNullOrWhiteSpace(attachmentsPath) || !Path.IsPathFullyQualified(attachmentsPath))
{
    throw new InvalidOperationException("Storage:AttachmentsPath must be an absolute private directory.");
}

builder.Services.AddSingleton(new PrivateFileStore(attachmentsPath));
builder.Services.AddSingleton<DocumentStore>();
builder.Services.AddGarageMotorSecurity(builder.Configuration);
// Contrato JSON estrito: números não são aceitos como string (o padrão Web permitiria "2020" em year).
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);

var migrationDataSource = NpgsqlDataSource.Create(migrationConnectionString);
builder.Services.AddSingleton(migrationDataSource);
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PartitionManager>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<PartitionManager>());
builder.Services.AddSingleton<MaintenanceGate>();
builder.Services.AddSingleton<FileReconciler>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<FileReconciler>());
builder.Services.AddSingleton<ExportStore>();
builder.Services.AddSingleton<ExportBuilder>();
builder.Services.AddSingleton<DeletionAuthorityStore>();
builder.Services.AddSingleton<OperationsWorker>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<OperationsWorker>());
builder.Services.AddSingleton<MaintenanceMonitor>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<MaintenanceMonitor>());

var app = builder.Build();
app.UseForwardedHeaders();
app.UseExceptionHandler(errorApplication => errorApplication.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    logUnhandledRequest(
        app.Logger,
        exception?.GetType().Name ?? "UnknownException",
        context.TraceIdentifier,
        null);
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    context.Response.ContentType = "application/problem+json";
    await context.Response.WriteAsJsonAsync(new
    {
        type = "about:blank",
        title = "Falha interna",
        status = StatusCodes.Status500InternalServerError,
        traceId = context.TraceIdentifier,
    });
}));
app.UseGarageMotorApiConventions();
app.UseCors("GarageMotor");
app.UseGarageMotorSecurity();
app.UseMiddleware<MaintenanceGateMiddleware>();
app.MapInstanceEndpoints();
app.MapIdentityEndpoints();
app.MapGarageEndpoints();
app.MapVehicleEndpoints();
app.MapExpenseEndpoints();
app.MapFuelEndpoints();
app.MapChargingEndpoints();
app.MapMaintenanceEndpoints();
app.MapDocumentEndpoints();
app.MapSearchEndpoints();
app.MapExportEndpoints();
await app.RunAsync();
return 0;

internal static class IdentityStoreFactory
{
    public static IdentityStore Create(IServiceProvider serviceProvider)
    {
        return new IdentityStore(serviceProvider.GetRequiredService<Database>());
    }
}
