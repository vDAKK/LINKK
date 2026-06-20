using System.Data;
using LINKK.Broker;
using LINKK.Broker.Auth;
using LINKK.Broker.Data;
using LINKK.Broker.Endpoints;
using LINKK.Broker.Tokens;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);

var cfg = builder.Configuration;

builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.Configure<LINKK.Broker.Config.BrokerOptions>(cfg.GetSection("Broker"));
builder.Services.Configure<LINKK.Broker.Config.KeyVaultOptions>(cfg.GetSection("KeyVault"));

// Store — Azure SQL in prod. Connection string "Broker" required outside tests.
builder.Services.AddSingleton<IBrokerStore>(_ =>
{
    var connStr = cfg.GetConnectionString("Broker")
        ?? throw new InvalidOperationException("ConnectionStrings:Broker not configured.");
    return new SqlBrokerStore(() =>
    {
        IDbConnection c = new SqlConnection(connStr);
        c.Open();
        return c;
    });
});

builder.Services.AddSingleton<IApiKeyAuthenticator, ApiKeyAuthenticator>();
builder.Services.AddSingleton<ITenantAuthorizer, TenantAuthorizer>();

// State protector key from config.
builder.Services.AddSingleton<IStateProtector>(_ =>
    new StateProtector(cfg["Broker:StateHmacKeyBase64"]
        ?? throw new InvalidOperationException("Broker:StateHmacKeyBase64 not configured.")));

// Cert provider — Key Vault in prod (Task 10).
builder.Services.AddSingleton<ICertificateProvider, KeyVaultCertificateProvider>();

// Token acquirer — real MSAL adapter; cert provider wired in Task 10.
builder.Services.AddSingleton<ITokenAcquirer>(sp =>
    new MsalTokenAcquirer(
        cfg["Broker:PublisherAppId"] ?? throw new InvalidOperationException("Broker:PublisherAppId not configured."),
        sp.GetRequiredService<ICertificateProvider>().Get));
builder.Services.AddSingleton<ITokenMinter, TokenMinter>();

var app = builder.Build();

app.MapGet("/healthz", () => Results.Text("ok"));
app.MapTokenEndpoints();
app.MapConsentEndpoints();
app.MapTenantEndpoints();
app.MapAuditEndpoints();

app.Run();

public partial class Program { }
