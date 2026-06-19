# LINKK Broker

Token broker for LINKK's app-only multi-tenant auth (Slice 1).

## Run locally
```
cd broker
dotnet run --project src/LINKK.Broker
```
Requires config: `ConnectionStrings:Broker` (Azure SQL or local SQL), `Broker:PublisherAppId`,
`Broker:RedirectUri`, `Broker:StateHmacKeyBase64` (32 random bytes, base64), `KeyVault:VaultUri`,
`KeyVault:CertificateName`. Use user-secrets locally:
```
dotnet user-secrets set "Broker:StateHmacKeyBase64" "$(openssl rand -base64 32)"
```

## Publisher app registration (one-time, editor tenant)
- Multi-tenant (`signInAudience = AzureADMultipleOrgs`).
- API permissions (application): SharePoint `Sites.FullControl.All`, Graph `Sites.Read.All`.
- Upload the public cert; keep the PFX in Key Vault as a secret named `KeyVault:CertificateName`.
- Redirect URI (web): `{RedirectUri}`.
- Recommended: publisher verification (MPN) to avoid the "unverified publisher" consent screen.

## Endpoints
- `GET /healthz`
- `GET /consent/start?role=source|target&host={spHost}` (header `X-Api-Key`) → 302 to admin consent
- `GET /consent/callback` → writes tenant authorization
- `POST /token` (header `X-Api-Key`, body `{tenantId, resource}`) → `{accessToken, expiresOn}`
- `GET /tenants` (header `X-Api-Key`)
- `DELETE /tenants/{id}` (header `X-Api-Key`)

## DB bootstrap
`Schema.EnsureCreated` runs the idempotent DDL. Seed a licensee + API key manually:
```sql
INSERT INTO Licensee(Id,Name,Status,CreatedAtUnix) VALUES ('<guid>','Acme','active', 0);
INSERT INTO ApiKey(Hash,LicenseeId,CreatedAtUnix) VALUES ('<sha256-hex-of-key>','<guid>', 0);
```
