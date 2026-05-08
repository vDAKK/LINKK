# LINKK (working title)

Outil desktop de migration SharePoint Online → SharePoint Online,
intra-tenant et cross-tenant. Listes, bibliothèques, items, fichiers (avec
versions), pages, content types, site columns, permissions, groupes.

## Stack

- **.NET 10** (SDK 10.0.106)
- **Avalonia 11** + CommunityToolkit.Mvvm (UI cross-platform)
- **PnP.Framework** + **PnP.Core SDK** (provisioning, page transformation)
- **SharePoint Migration API** (REST direct, pour le contenu en bulk)
- **MSAL.NET** (auth duale : app-only certificat + délégué interactif)
- **Microsoft.Graph** (users, groupes, sites)
- **Microsoft.SharePoint.Client** (CSOM, pour permissions et legacy)
- **Polly** (throttling, retry, circuit-breaker)
- **SQLite** + Dapper (état des jobs, idempotence, reprise)
- **Serilog** (logs structurés)
- **Velopack** (packaging cross-platform et auto-update)

## Architecture (in-process, pas d'IPC)

```
UI (Avalonia + MVVM)
   │
Application (Job orchestrator, DAG planner, Throttling governor)
   │
Domain (entités pures)
   │
Workers (MigrationApi, Provisioning, Permissions, Identity, Discovery, Pages)
   │
Infrastructure (SQLite, MSAL, Serilog, Polly)
```

## Statut

Phase 0 — Fondations : scaffolding solution.

## Prérequis dev

- .NET 10 SDK
- (Optionnel) deux tenants M365 dev pour tests d'intégration

## Build

```pwsh
dotnet build
dotnet test
```

## Plan complet

Voir `docs/architecture.md` pour le plan d'architecture détaillé et les
phases de livraison.
