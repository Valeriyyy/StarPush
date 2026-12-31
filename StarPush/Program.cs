using Application.Bindings;
using Application.Connections;
using Application.Pipeline;
using Application.Runtime;
using Application.Services;
using Application.Services.Interfaces;
using Application.Targets;
using Application.Writeback;
using Dapper;
using Database.DataProtection;
using Database.Repositories;
using Database.Repositories.Interfaces;
using Database.Targets;
using Database.Utilities;
using Database.Writeback;
using GrpcClient;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Salesforce;
using Salesforce.Auth;
using Salesforce.Clients;
using Salesforce.Writeback;
using Serilog;
using StarPush;
using StarPush.Health;
using StarPush.Runtime;
using StarPush.Schemas;
using StarPush.Strategies;
using StarPush.Telemetry;
using StarPush.Writeback;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// Deployment-level settings only. Everything org-specific — credentials, org URL, org id, channel — lives in
// the App Database as the Org Connection, so nothing here is a secret and nothing here needs a restart to change.
builder.Services.Configure<SalesforceConfig>(config.GetSection(nameof(SalesforceConfig)));
builder.Services.AddSingleton(TimeProvider.System);

builder.Logging.AddSerilog();
builder.Services.AddSerilog((serilogServices, lc) => lc
    .ReadFrom.Configuration(config)
    .ReadFrom.Services(serilogServices)
    .Enrich.FromLogContext());

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => {
        resource.AddService(serviceName: "StarPushService")
            .AddAttributes(new Dictionary<string, object> {
                { "service.namespace", "StarPushService" },
                { "service.version", "1.0.0" },
                { "service.instance.id", "StarPushService-1" }
            });
    })
    .WithMetrics(meterProviderBuilder => {
        meterProviderBuilder.AddMeter(WritebackTelemetry.Name)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation();
    }).WithTracing(tracerProviderBuilder => {
        tracerProviderBuilder.AddSource(WritebackTelemetry.Name)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();
    });

builder.Services.AddMemoryCache();
SqlMapper.AddTypeHandler(new SqlTimeOnlyTypeHandler());
SqlMapper.AddTypeHandler(new JsonStringDictionaryTypeHandler());
builder.Services.AddSingleton<IMetaRepository, MetaRepository>();
builder.Services.AddSingleton<IAvroSchemaRepository, AvroSchemaRepository>();
builder.Services.AddSingleton<IPlatformEventChannelRepository, PlatformEventChannelRepository>();
builder.Services.AddSingleton<ICheckpointRepository, CheckpointRepository>();
builder.Services.AddSingleton<IOrgConnectionRepository, OrgConnectionRepository>();
builder.Services.AddSingleton<IWritebackFailureRepository, WritebackFailureRepository>();
builder.Services.AddSingleton<IInboundFailureRepository, InboundFailureRepository>();
builder.Services.AddSingleton<IIncidentRepository, IncidentRepository>();

#region Data Protection
// The one secret this application stores is a private key it generated for itself. The key ring lives in the
// App Database so a restart needs no operator, and is itself protected by a certificate resolved from OUTSIDE
// that database — a key ring sitting beside the ciphertext it protects defends against nothing. See
// docs/adr/0002.
builder.Services.AddSingleton<IProtectingCertificateResolver, ProtectingCertificateResolver>();
builder.Services.AddSingleton<DapperXmlRepository>();

builder.Services.AddSingleton<ISecretProtector>(sp => {
    var resolver = sp.GetRequiredService<IProtectingCertificateResolver>();
    var resolution = resolver.Resolve();
    var logger = sp.GetRequiredService<ILogger<SecretProtector>>();

    if (!resolution.Resolved) {
        // No protecting key means no key ring is persisted at all. Writing an unprotected one to the database
        // would be worse than useless: it would look like encryption while providing none, and the operator
        // would not learn otherwise until it mattered. The host still starts, and the API says what to supply.
        var attempts = string.Join("; ", resolution.Attempts);
        sp.GetRequiredService<ILogger<Program>>().LogWarning(
            "No Data Protection protecting certificate was found, so Salesforce credentials cannot be stored. " +
            "Supply one through DataProtection:ProtectingCertificate. Tried: {Attempts}", attempts);

        return new SecretProtector(null, attempts, logger);
    }

    // A private container, not the application's: ASP0000 warns about copying the app's singletons, but this one
    // holds only the Data Protection stack, keeping the key ring that guards stored secrets apart from the one
    // ASP.NET Core uses for cookies and TempData.
#pragma warning disable ASP0000
    var dataProtection = new ServiceCollection()
        .AddLogging()
        .AddDataProtection()
        // Explicit, so purpose strings stay stable across deployments and container names.
        // Legacy product name; must not change — stored secrets are bound to it.
        .SetApplicationName("SalesforceGrpc")
        .ProtectKeysWithCertificate(resolution.Certificate!)
        .Services
        .AddSingleton<IXmlRepository>(
            _ => sp.GetRequiredService<DapperXmlRepository>())
        .BuildServiceProvider();
#pragma warning restore ASP0000

    return new SecretProtector(
        dataProtection.GetRequiredService<IDataProtectionProvider>(), resolution.Source, logger);
});
#endregion

builder.Services.AddSingleton<IOrgConnectionProvider, OrgConnectionProvider>();
builder.Services.AddSingleton<IBootstrapStateStore, BootstrapStateStore>();
builder.Services.AddSingleton<IOrgConnectionSource, StoredOrgConnectionSource>();
builder.Services.AddSingleton<ISalesforceBootstrapClient, SalesforceBootstrapClient>();
// Self-Configuration rests on an assumption not yet proved against a real org — that an OAuth access token is
// accepted as the Metadata API SessionHeader. Until it is, this stands in and tells the user what to do in
// Setup by hand, which is the documented fallback for orgs that would refuse the deploy anyway.
builder.Services.AddSingleton<IOrgSelfConfigurator, ManualRegistrationConfigurator>();
builder.Services.AddScoped<IOrgConnectionService, OrgConnectionService>();


#region Target Connection
// The Target Database is reached through the stored Target Connection, never through configuration. One
// profile per engine; the catalog refuses to construct if any engine is missing a profile.
var debugQuery = config.GetValue<bool>("DebugQuery");
builder.Services.AddSingleton<ITargetEngineProfile>(sp => new PostgresEngineProfile(sp.GetRequiredService<ILoggerFactory>(), debugQuery));
builder.Services.AddSingleton<ITargetEngineProfile>(sp => new SqlServerEngineProfile(sp.GetRequiredService<ILoggerFactory>(),
    sp.GetRequiredService<IWritebackPositionStore>(), debugQuery));
builder.Services.AddSingleton<IWritebackPositionStore, WritebackPositionRepository>();
builder.Services.AddSingleton<ITargetEngineProfile>(sp => new MySqlEngineProfile(sp.GetRequiredService<ILoggerFactory>(),
    sp.GetRequiredService<IWritebackPositionStore>(), debugQuery));
builder.Services.AddSingleton<ITargetEngineProfile>(sp => new SqliteEngineProfile(sp.GetRequiredService<ILoggerFactory>(), debugQuery));
builder.Services.AddSingleton<ITargetEngineCatalog, TargetEngineCatalog>();
builder.Services.AddSingleton<ITargetConnectionRepository, TargetConnectionRepository>();
builder.Services.AddSingleton<ITargetConnectionProvider, TargetConnectionProvider>();
builder.Services.AddScoped<ITargetConnectionService, TargetConnectionService>();
builder.Services.AddScoped<IPipelineStatusService, PipelineStatusService>();
#endregion

builder.Services.AddTransient<IEventStrategy, CreateStrategy>();
builder.Services.AddTransient<IEventStrategy, UpdateStrategy>();
builder.Services.AddTransient<IEventStrategy, DeleteStrategy>();
builder.Services.AddTransient<IEventStrategy, UndeleteStrategy>();
builder.Services.AddTransient<EventResolver>();

builder.Services.AddSingleton<IConfigurationChangeSignal, ConfigurationChangeSignal>();
builder.Services.AddScoped<ISalesforceSchemaClient, SalesforceSchemaClient>();
builder.Services.AddScoped<IBindingService, BindingService>();
builder.Services.AddScoped<IPlatformEventService, PlatformEventService>();
     
builder.Services.AddSingleton<ISalesforceTokenClient, SalesforceTokenClient>();
builder.Services.AddTransient<SalesforceAuthHandler>();

// Bare named clients: the token and authorize endpoints are on login/test.salesforce.com, which is derived
// from the connection's production/sandbox flag rather than configured, and neither carries a bearer token.
builder.Services.AddHttpClient(SalesforceTokenClient.HttpClientName)
    .AddPolicyHandler(SalesforcePollyPolicies.RetryWithBackoff());
builder.Services.AddHttpClient(SalesforceBootstrapClient.HttpClientName)
    .AddPolicyHandler(SalesforcePollyPolicies.RetryWithBackoff());

var salesforceConfig = config.GetSection(nameof(SalesforceConfig)).Get<SalesforceConfig>() ?? new SalesforceConfig();

builder.Services.AddGrpcClient<PubSub.PubSubClient>("SFPubSubClient", options => {
    // One endpoint for production and sandbox alike; configurable only for EU data-residency orgs.
    options.Address = new Uri(salesforceConfig.PubSubEndpoint);
}).AddCallCredentials(async (_, metadata, serviceProvider) => {
    // The stream runs as the Run-as User, whose permissions bound what it can see. The tenant id comes from
    // the Org Connection's discovered org id — it is not something the user is asked for, and it is not in
    // configuration any more.
    var tokenClient = serviceProvider.GetRequiredService<ISalesforceTokenClient>();
    var connections = serviceProvider.GetRequiredService<IOrgConnectionProvider>();

    var connection = await connections.GetAsync().ConfigureAwait(false)
                     ?? throw new NoOrgConnectionException();
    var authResponse = await tokenClient.GetAuthToken(SalesforceIdentity.RunAsUser).ConfigureAwait(false);

    metadata.Add("accesstoken", authResponse.AccessToken!);
    metadata.Add("instanceurl", authResponse.InstanceUrl!);
    metadata.Add("tenantid", connection.OrgId
        ?? throw new InvalidOperationException(
            "The Org Connection has no org id, so the Pub/Sub tenant is unknown. Verify the connection first."));
});

// No BaseAddress. The org's host is discovered on the first successful token exchange, so at the moment these
// clients are constructed there may be no org to point at — and Disconnect can replace it without a restart.
// BaseSalesforceClient resolves it per request instead.
builder.Services.AddHttpClient<SalesforceRestClient>(client => {
        client.DefaultRequestHeaders.Add("Accept", "application/json");
    }).AddHttpMessageHandler<SalesforceAuthHandler>()
.AddPolicyHandler(SalesforcePollyPolicies.RetryWithBackoff());

// Writeback writes records and reads describes through the REST client; describes are cached because every
// Binding validation and every Writeback plan reads one.
builder.Services.AddTransient<ISalesforceRecordWriter>(sp => sp.GetRequiredService<SalesforceRestClient>());
builder.Services.AddTransient<ISObjectDescriber, CachedSObjectDescriber>();
builder.Services.AddTransient<WritebackProcessor>();
builder.Services.AddSingleton<WritebackHealth>();
builder.Services.AddSingleton<IWritebackHealth>(sp => sp.GetRequiredService<WritebackHealth>());
builder.Services.AddSingleton<InboundHealth>();
builder.Services.AddSingleton<IInboundHealth>(sp => sp.GetRequiredService<InboundHealth>());
builder.Services.AddSingleton<IIncidentRecorder, IncidentRecorder>();
builder.Services.AddScoped<IWorkerStatusService, WorkerStatusService>();

builder.Services.AddHttpClient<SalesforceToolingClient>(client => {
    client.DefaultRequestHeaders.Add("Accept", "application/json");
}).AddHttpMessageHandler<SalesforceAuthHandler>()
.AddPolicyHandler(SalesforcePollyPolicies.RetryWithBackoff());
     
//create the directory to save avro files
var schemaSaveDir = config.GetValue<string>("AvroSchemaSaveDirectory");
if (schemaSaveDir != null && !Directory.Exists(schemaSaveDir)) {
    Directory.CreateDirectory(schemaSaveDir);
}

// First, so the application's start is recorded before the workers report anything and its stop after they end.
builder.Services.AddHostedService<LifecycleIncidents>();
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<WritebackWorker>();
builder.Services.AddHostedService<SecretProtectionStartupCheck>();

builder.Services.AddHealthChecks()
    .AddCheck<OrgConnectionHealthCheck>(OrgConnectionHealthCheck.Name)
    .AddCheck<TargetConnectionHealthCheck>(TargetConnectionHealthCheck.Name);

builder.Services.AddControllersWithViews();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

var writebackHealth = app.Services.GetRequiredService<WritebackHealth>();
WritebackTelemetry.LagGauge(() => writebackHealth.Lag?.Bytes);
WritebackTelemetry.LagAgeGauge(() => writebackHealth.Lag?.Age);

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment()) {
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.MapControllers();
app.MapHealthChecks("/health");

app.Run();
