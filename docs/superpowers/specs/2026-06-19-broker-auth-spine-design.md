# Spec — Spine Auth : app-only multi-tenant via broker (Slice 1)

> Date : 2026-06-19
> Statut : design validé, prêt pour plan d'implémentation
> Périmètre : **Slice 1 uniquement** (spine auth). Comptes/licensing, billing/quotas, isolation avancée = specs séparés ultérieurs.

## 1. Contexte & problème

Aujourd'hui LINKK exige que **chaque tenant** (source et cible) crée une app registration Azure AD et lui accorde les permissions SharePoint/Graph/Power Platform, puis configure clientId/tenantId dans l'onglet Connexions. Friction majeure, surtout cross-tenant et pour des clients non techniques.

Objectif : modèle façon ShareGate — **une seule app registration éditeur multi-tenant** que l'admin du tenant client **consent**, sans rien créer de son côté. Plus d'app reg par tenant.

Décisions cadrées en amont (validées avec l'utilisateur) :
- **Modèle d'auth : app-only + backend broker** (parité ShareGate complète : aucun compte requis dans le tenant client, cross-tenant, unattended).
- **Usage : produit SaaS multi-client** (des clients achètent LINKK et le font tourner eux-mêmes).
- **Hosting broker : Azure** (ASP.NET Core + Azure Key Vault).
- **Authn desktop→broker : clé API par licencié**.
- **Modèle broker : approche A « mint-and-return »** (le broker minte et renvoie le token app-only ; le desktop appelle SP/CSOM directement).

### Contrainte de sécurité centrale
Un cert éditeur unique chez le broker peut minter des tokens `Sites.FullControl.All` pour **tout** tenant ayant consenti. Le broker DOIT garantir qu'un licencié n'obtient des tokens **que** pour les tenants qu'il a lui-même fait consentir. → table d'autorisation `(licencié ↔ tenant)`, alimentée via un `state` signé pendant le flow admin-consent.

## 2. Architecture d'ensemble

```
┌─ Tenant ÉDITEUR (éditeur LINKK) ────────────────────┐
│  App reg multi-tenant "LINKK"                        │
│   signInAudience = AzureADMultipleOrgs               │
│   SP app perm: Sites.FullControl.All                 │
│   Graph app perm: Sites.Read.All (discovery)         │
│   credential = CERTIFICAT (jamais distribué)         │
│                                                      │
│  Broker (ASP.NET Core, Azure App Service)            │
│   ├─ Key Vault (cert éditeur, via managed identity)  │
│   ├─ DB: Licensee, ApiKey, TenantAuthz, MintAudit    │
│   └─ endpoints: /consent/*, /token, /tenants         │
└─────────────────────────────────────────────────────┘
        ▲ apiKey + tenantId + spHost          │ token app-only (1h)
        │                                      ▼
┌─ Desktop LINKK (chez le client) ────────────────────┐
│  BrokerSharePointTokenProvider : ISharePointToken…  │
│   → SharedMsalAuthProvider → PnP.Core + CSOM         │
│  Clé API stockée chiffrée (DPAPI / Keychain)         │
└─────────────────────────────────────────────────────┘
        │ appels SP REST/CSOM directs (token en main)
        ▼
   Tenants CLIENT source + cible (SharePoint Online)
```

Principe : le **data path migration ne change pas**. Le desktop troque uniquement l'acquisition de token (MSAL délégué local → appel HTTP au broker). Le certificat éditeur vit exclusivement dans Azure Key Vault.

L'abstraction `ISharePointTokenProvider` (couche Domain) découple déjà l'acquisition de token ; `SharedMsalAuthProvider` route PnP.Core **et** CSOM via cette interface. Le broker se branche à ce point → refonte desktop minimale.

## 3. Flow admin-consent (par tenant client)

1. Opérateur ajoute un tenant (source ou cible) dans l'onglet Connexions → bouton **« Autoriser ce tenant »**.
2. Desktop ouvre le navigateur sur le **broker** : `GET /consent/start?apiKey=…&role=source|target`.
   Le broker génère un `state` **signé** `{licenseeId, nonce, role, ts}` et redirige vers :
   ```
   https://login.microsoftonline.com/organizations/v2.0/adminconsent
     ?client_id={LINKK_APP_ID}
     &redirect_uri={broker}/consent/callback
     &scope=https://{spHost}/.default
     &state={signé}
   ```
3. L'admin **du tenant client** se connecte et consent tenant-wide → SharePoint provisionne un service principal LINKK dans son tenant.
4. Redirect `→ /consent/callback?tenant={tenantClientId}&admin_consent=True&state=…`.
   Le broker valide la signature + fraîcheur du `state`, puis écrit la ligne d'autz `(licenseeId, tenantClientId, role, consentedAt)`.
5. Le broker affiche une page « Tenant T autorisé ». Le desktop poll `GET /tenants?apiKey=` → voit T autorisé → débloque la suite du wizard.

Sécurité : sans la ligne d'autz, `/token` refuse (403). Le `state` signé empêche un licencié de s'attribuer le consent déclenché par un autre.

## 4. Endpoints broker

| Endpoint | Entrée | Sortie | Notes |
|---|---|---|---|
| `GET /consent/start` | apiKey, role | 302 → adminconsent | génère le `state` signé |
| `GET /consent/callback` | tenant, admin_consent, state | page HTML statut | valide `state`, écrit autz |
| `GET /tenants` | apiKey | liste des tenants autorisés (id, role, consentedAt) | poll desktop |
| `POST /token` | apiKey, tenantId, resource (spHost) | `{ access_token, expiresOn }` | **cœur** : check autz → client-credentials cert, authority=`/{tenantId}`, scope=`{spHost}/.default` |
| `DELETE /tenants/{id}` | apiKey | 204 | révoque l'autz côté broker |

`POST /token` :
- Vérifie `apiKey` (hash) → `licenseeId`.
- Vérifie `(licenseeId, tenantId)` présent et non révoqué dans `TenantAuthz`.
- Mint via MSAL `ConfidentialClientApplication` (cert Key Vault), authority `https://login.microsoftonline.com/{tenantId}`, scope `{spHost}/.default`.
- Cache token app-only par `(tenantId, resource)` en mémoire broker (durée ~1h), refresh avant expiry.
- Rate-limit basique par apiKey.
- Écrit `MintAudit` (qui, quel tenant, quelle resource, quand).

## 5. Refonte desktop

- **Nouveau** `BrokerSharePointTokenProvider : ISharePointTokenProvider` (`App.Infrastructure`) → HTTP `POST /token`, cache local court, retry Polly.
- L'interface `ISharePointTokenProvider` gagne le **tenantId** :
  `GetSharePointTokenAsync(string spHost, Guid tenantId, CancellationToken ct)` (aujourd'hui spHost seul). `SharedMsalAuthProvider` passe le tenant de la `TenantConnection`.
- `TenantConnection` : `AppClientId` / `CertificateThumbprint` / `CertificatePath` deviennent **obsolètes** (plus d'app reg par tenant). Ajout `Role` (source/target) et statut `Authorized` (dérivé du broker).
- `ConnectionViewModel` : remplace les champs clientId/tenantId manuels par : un champ clé API (saisi 1×), un bouton « Autoriser tenant », un statut d'autz live. Supprime `DefaultClientId` (Azure PowerShell first-party).
- `PnPContextProvider` : `_sharedTokens` devient **non-optionnel** (mode broker) ; suppression du fallback `InteractiveAuthenticationProvider`. Le reste (cache contextes, `ResetAsync` préservant l'auth provider) **inchangé**.
- CSOM : continue de tirer le bearer via l'auth provider → transparent.
- Stockage clé API : DPAPI (Windows) / Keychain (macOS).

## 6. Data model broker (DB)

```
Licensee    { Id, Name, Status, CreatedAt }
ApiKey      { Hash, LicenseeId, CreatedAt, RevokedAt? }              -- jamais stockée en clair
TenantAuthz { LicenseeId, TenantId, Role, ConsentedAt, RevokedAt? }  -- PK (LicenseeId, TenantId)
MintAudit   { Id, LicenseeId, TenantId, Resource, At }              -- append-only
```

Slice 1 : `Licensee` / `ApiKey` seedés à la main (1-2 licenciés de test). Onboarding/licensing réel = slice futur.
Stockage : Azure SQL ou Postgres + Dapper (cohérent avec SQLite/Dapper de l'app desktop).

## 7. Erreurs

| Cas | Réponse broker | Comportement desktop |
|---|---|---|
| Tenant non autorisé | `403 tenant_not_authorized` | propose de lancer le consent |
| Consent admin refusé / annulé | page erreur claire | message + relance possible |
| Cert / Key Vault indisponible | `503` | retry (Polly) |
| apiKey invalide / révoquée | `401` | invite à reconfigurer la clé |
| `AADSTS` au mint (perms manquantes) | `502` + log détaillé | message actionnable (vérifier consent) |

## 8. Stratégie de test

- **Broker unit** : signature/validation du `state` ; check d'autz ; mint avec cert mocké ; mapping des erreurs AADSTS.
- **Broker intégration** : `POST /token` contre un vrai tenant dev consenti (cert réel Key Vault).
- **Desktop unit** : `BrokerSharePointTokenProvider` (HTTP mocké), cache, retry, stockage chiffré de la clé.
- **E2E** : consent d'un tenant dev → copie d'1 liste cross-tenant en app-only de bout en bout (réutilise `App.Integration.Tests`).

## 9. Hors scope (Slice 1)

- Licensing / billing / quotas / onboarding licencié (UI + backend).
- Power Platform app-only (le custom-form reste sur le chemin délégué, toujours bloqué côté API MS).
- `Sites.Selected` (least-privilege) — on reste sur `Sites.FullControl.All` pour l'instant.
- Full proxy du trafic SP par le broker (approche B) — réservé au slice billing/metering si besoin.
- Publisher verification (MPN) — à faire avant distribution réelle, hors code.
- Liaison de la ressource/host consenti au mint : `/token` autorise sur `(licencié, tenant)` uniquement et minte pour tout host du tenant ; persister le host consenti sur `TenantAuthz` + cross-check au mint = slice future (prérequis `Sites.Selected`).
- Application du `Role` (source/target) à l'émission du token : le rôle est enregistré mais informatif au mint pour slice 1.
- Exposition de la clé API dans l'URL `/consent/start` (historique navigateur + logs serveur) : accepté slice 1, à remplacer par un ticket de consentement à usage unique.
- Rate-limit sur `/token` (spec §4) : non implémenté slice 1.

## 10. Risques & notes

- **Cert unique = secret de haute valeur.** Compromission = exposition de tous les tenants consentis. Mitigation : Key Vault + managed identity, rotation de cert, audit append-only, accès broker restreint.
- **`Sites.FullControl.All` est très privilégié** → les admins clients scruteront le consent. Publisher verification atténue l'écran « éditeur non vérifié ».
- **Source ET cible doivent consentir** (lecture source, écriture cible) — deux flows admin-consent par job cross-tenant.
- Migration des connexions existantes : les champs cert/clientId par tenant deviennent ignorés ; prévoir un nettoyage du `JsonConnectionStore` / `SqliteJobStore` si des connexions legacy sont persistées.
