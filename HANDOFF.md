# LINKK — Handoff / état actuel

> Snapshot pour reprendre le projet sur une autre machine (ou après un break).
> Dernière mise à jour : `2026-05-12 15:45` (custom-form-migration POC).

---

## Quick start sur une nouvelle machine

```bash
git clone https://github.com/vDAKK/LINKK.git
cd LINKK
dotnet restore
dotnet build src/App.Desktop/App.Desktop.csproj
dotnet run --project src/App.Desktop/App.Desktop.csproj
```

Auth interactive MSAL — un popup navigateur s'ouvre au premier appel SP.
Le token est gardé en cache pour la session ; le `ResetAsync` du
`PnPContextProvider` dans `App.Infrastructure/SharePoint/` ne le détruit pas.

Logs : `~/Library/Application Support/LINKK/logs/linkk-{date}.log`
(macOS) ou équivalent sur Windows.

---

## Où on en est (fonctionnel)

Migration **list-by-list cross-tenant** opérationnelle de bout en bout :

| Surface                          | État    | Notes |
|----------------------------------|---------|-------|
| Schéma (champs custom)           | ✓       | SchemaXml replay via `TargetSchemaProvisioner` |
| Items (Text/Choice/Date/Number/Bool/MultiChoice) | ✓ | Via CSOM avec valeurs typées |
| Lookup fields                    | ✓       | Remap source ItemId → target ItemId via `MappingService` |
| User fields                      | ✓       | Claims string + `EnsureUser` côté CSOM |
| Author / Editor / Created / Modified | ✓   | `UpdateOverwriteVersion()` (= `SystemUpdate(false)` ShareGate) |
| Vues (CAML, ViewFields, formatters) | ✓    | Avec fallback raw REST quand FORMS bug |
| Site columns / CTs               | ✓       | `SiteSchemaCopyService` |
| Permissions                      | ✓       | List + item + site role assignments |
| Pages modernes                   | partiel | `App.Workers.Pages` (jamais fini de tester end-to-end) |
| Bibliothèques (fichiers)         | ✓       | PnP.Core path (chunked upload + versions) |
| Mode "items only"                | ✓ MVP   | Cf. section dédiée plus bas |

---

## Architecture — fichiers clés

### Workers / pipeline copie
- `src/App.Workers.MigrationApi/ListCopy/ListCopyService.cs` — **fichier central**, ~3000 lignes :
  - `CopyListAsync` orchestre par liste
  - `CopyListItemsViaRawRestAsync` est le path PRIMAIRE pour items (non-library)
  - `AddItemViaCsomAsync` est le writer ShareGate-équivalent
  - `ComputeFieldPlan` mappe source→target (avec fallback Title)
- `src/App.Workers.MigrationApi/ListCopy/MultiListCopyService.cs` — Kahn topo-sort + per-list overrides
- `src/App.Workers.MigrationApi/ListCopy/TargetSchemaProvisioner.cs` — création des champs target
- `src/App.Workers.MigrationApi/ListCopy/ListCopyOptions.cs` — `ListCopyMode` enum, options par liste
- `src/App.Workers.MigrationApi/SiteSchema/SiteSchemaCopyService.cs` — site columns + CTs

### Infrastructure
- `src/App.Infrastructure/SharePoint/PnPContextProvider.cs` — cache contextes + `ResetAsync` qui PRÉSERVE le auth provider (pas de re-popup)

### UI (Avalonia)
- `src/App.Desktop/Views/MigrationView.axaml` — wizard 3 étapes, grille des listes
- `src/App.Desktop/ViewModels/MigrationViewModel.cs` — état global migration
- `src/App.Desktop/ViewModels/SelectableListItemViewModel.cs` — état per-list (sélection, mode, target, filter)
- `src/App.Desktop/Views/JobHistoryView.axaml` — historique avec pills / filtres

---

## Décisions architecturales importantes

### Pourquoi raw REST + CSOM, pas PnP.Core pour items
PnP.Core 1.15 a un bug **FORMS enum-deser** persistant
(`Requested value 'FORMS' was not found`) qui se déclenche sur les listes
ayant un champ `ListExperience` à valeur "FORMS" — les items deviennent
illisibles via l'indexer `IListItem[fieldName]`. Solution :

1. **Lecture source** = raw REST GET `/Items?$select=…` (parsing JSON manuel)
2. **Écriture target** = CSOM (`Microsoft.SharePoint.Client.ClientContext`)
   - Token bearer récupéré via `ctx.AuthenticationProvider.GetAccessTokenAsync`
   - `ListItem.UpdateOverwriteVersion()` pour préserver Author/Editor/Created/Modified
   - `EnsureUser` pour résoudre les principals cross-tenant

### `ListCopyMode` (renommé pour éviter clash avec `Domain.MigrationMode`)
```csharp
public enum ListCopyMode {
    StructureAndContent = 0,  // par défaut : provision target list + tout copier
    ItemsOnly = 1,            // skip schema/CT/views, items dans liste cible existante
}
```

### Pipeline d'un item (CSOM AddItem)
1. Pre-resolve users (`EnsureUser` + `Load`) — premier `ExecuteQuery`
2. `list.AddItem(...)` + setters typés simples + setters User/Lookup + setters audit
3. `UpdateOverwriteVersion()` (audit preservation, no version bump)
4. `Load(newItem.Id)` + second `ExecuteQuery` (commit atomique)

⚠️ CRITIQUE : tous les setters DOIVENT être dans le même batch que `Update*()`.
Les splitter sur deux ExecuteQuery causait silently des items à blanc.

---

## Pièges / patches cross-tenant accumulés

Tous documentés dans le code, mais résumés ici :

1. **CT linking échoue** (CT IDs sont per-tenant) → `LinkListContentTypesAsync`
   reset `ContentTypesEnabled=false` quand 0 CT linké, sinon AddItem renvoie
   `500 Cannot complete this action`.

2. **Champs spéciaux Reservations** (`AllDayEvent`, `Recurrence`,
   `CrossProjectLink`) sont `Sealed=TRUE` et bloquent AddItem même cachés.
   Filtrés à la source dans `TargetSchemaProvisioner.IsCopyableField`
   (`IncompatibleSpecialFieldTypes`).

3. **`CreateFieldAsXml` ignore `Name="…"`** : SP URL-encode le DisplayName
   à la place. Source `StartDateTime` → target `Start_x0020_date`.
   `ComputeFieldPlan` fait un fallback **2-passes** :
   - Pass 1 : InternalName direct match (claim le target name)
   - Pass 2 : Title fallback, **skip si target déjà claimed**
   - `FieldPlan.SourceToTargetName` traduit au write time

4. **OData annotations** (`odata.type`, `@odata.etag`, `__metadata`) +
   **system *Id companions** (`AuthorId`, `EditorId`) doivent être filtrés
   du dict des form values — sinon SP renvoie 400 "Column does not exist".
   Helpers : `IsODataAnnotation`, `SystemFieldsBlacklist`.

5. **Reset PnP context entre lists** : `_contexts.ResetAsync(job.Source)`
   est UNCONDITIONAL après chaque list copy (même succès) parce que les
   fallbacks raw-REST polluent le cache PnP.Core.

6. **Defaults SP au create** : si on n'envoie PAS un champ, SP applique le
   `<Default>` du SchemaXml. Pour copier source-empty fidèlement, il faut
   PASSER null explicitement (filtre Null retiré dans le collector).

---

## Mode "Items Only" (MVP — feature en cours)

**Status** : structure backend + UI live, picker avancé STUB.

Workflow utilisateur :
1. Charger les listes source
2. Cocher "Items only" sur une row → sub-row apparaît avec :
   - Dropdown "Liste cible" (auto-matché par titre)
   - TextBox "Filtre OData" (ex. `Status eq 'Active'`)
   - Bouton "Choisir items…" (toast "à venir" pour l'instant)
3. Run normalement

Backend :
- `ListCopyOptions.Mode = ItemsOnly` + `TargetListId` + `ItemFilterCaml` + `ItemIds`
- `CopyListAsync` skip toutes les phases schéma/CT/vues quand `ItemsOnly`
- `CopyListItemsViaRawRestAsync` ajoute `$filter=…` à la query GET source

**Reste à faire** : grille de sélection avancée (load items source, checkboxes,
pagination, search). Les `ItemIds` sont déjà câblés bout en bout — il "suffit"
de construire la grille qui populate `SelectedItemIds`.

---

## Migration de formulaires Power Apps custom (en cours — bloqué côté API MS)

Feature ajoutée pour migrer un formulaire Power Apps custom d'une liste SP
vers une autre, soit pendant la migration SP soit en standalone via un
nouvel onglet **"Formulaires Power Apps"**.

### Ce qui marche end-to-end

| Phase | État | Notes |
|---|---|---|
| Détection form custom sur une liste | ✓ testé OK | SP REST `_api/web/lists(guid)/RootFolder/Properties` lit le marker `vti_x005f_listformwebpartappid` (ou variantes). Beaucoup plus fiable que scanner Power Apps API par `appType=FormApp`. |
| Strip form custom (target list) | ✓ code complet | CSOM ProcessQuery clear les property bag entries `vti_x005f_listformwebpartjslink` + variantes. |
| Export `.msapp` brut (source app) | ✓ testé OK | `GET /apps/{id}` → `properties.appUris.documentUri.value` → GET avec bearer (PowerApps service token). |
| Rewrite `.msapp` (TenantId/SiteId/WebId/ListId/SiteCollectionUrl/EntitySetName) | ✓ via `Microsoft.PowerPlatform.Formulas.Tools` (NuGet 0.8.2735.117-preview). Unpack → walker JSON sur `DataSources.json` → repack avec checksum recompé. |
| Save msapp rewriten sur disque | ✓ marche | `~/Downloads/LINKK-FormMigration/{listname}_{appid8}_{ts}.msapp` |
| **Auto-import** sur env cible | ❌ **bloqué** | Voir section "Wall" plus bas. |

### Architecture custom-form

```
src/App.Domain/
  ISharePointTokenProvider.cs            ← interface neutre dans Domain pour
                                            que PnP.Core et PowerPlatformAuth
                                            partagent le même MSAL client
                                            (= un seul popup auth)

src/App.Infrastructure/SharePoint/
  SharedMsalAuthProvider.cs              ← impl IAuthenticationProvider PnP.Core
                                            qui délègue à ISharePointTokenProvider

src/App.Workers.PowerPlatform/
  ICustomFormDetector.cs / CustomFormDetector.cs
                                         ← détecte par SP property bag d'abord,
                                            fallback Power Apps API
  IMsappRewriter.cs / MsappRewriter.cs   ← unpack/edit DataSources/repack
                                            via Microsoft.PowerPlatform.Formulas.Tools
  SolutionPackager.cs                    ← TENTATIVE wrap msapp dans solution
                                            Power Platform (échoué — voir Wall)
  ICustomFormMigrator.cs / CustomFormMigrator.cs
                                         ← orchestrateur :
                                            1) export source
                                            2) resolve target SP IDs via PnP
                                            3) rewrite msapp
                                            4) import (BLOQUÉ — fallback disk)

src/App.Desktop/
  ViewModels/CustomFormMigrationViewModel.cs
  Views/CustomFormMigrationView.axaml    ← vue standalone (onglet "Formulaires
                                            Power Apps" dans MainWindow)
  ViewModels/MigrationViewModel.cs       ← extension : per-list action
                                            (None / Migrate / Strip) +
                                            wizard step FormsMapping
```

### Le "Wall" — pourquoi l'auto-import est bloqué

Microsoft a **fermé/déplacé** toutes les APIs publiques pour importer un Canvas
App via REST. Tous les endpoints suivants retournent **404** sur notre tenant
(et sont vraisemblablement morts globalement) :

```
POST  https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{env}/exportPackage
POST  https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{env}/importPackage
POST  https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{env}/generateResourceStorage
POST  https://api.powerapps.com/providers/Microsoft.PowerApps/environments/{env}/listPackageResources
POST  https://api.powerapps.com/providers/Microsoft.PowerApps/apps/getDocumentUploadUrl
POST  /providers/Microsoft.BusinessAppPlatform/scopes/admin/environments/{env}/exportPackage  ← idem
PUT   /providers/Microsoft.PowerApps/apps/{newGuid}                                          ← idem
```

Endpoints REGIONAUX testés (toujours 404) :
- `europe.api.powerapps.com`
- `switzerland.api.powerapps.com` (tenant CH du user)
- `api.bap.microsoft.com` (BAP)

**Le HAR de make.powerapps.com** (capturé par l'user) révèle que MS a migré
vers un nouvel endpoint **per-tenant** :
```
https://{tenant-guid-no-dashes-first28}.{2chars}.tenant.api.powerplatform.com/...
```
Avec une **nouvelle audience JWT** : `aud: https://api.powerplatform.com`
(pas `service.powerapps.com` qu'on utilise). On ne sait pas le path exact
pour exportPackage parce que l'utilisateur a capturé le HAR de la page mais
pas du bouton Export.

### État actuel du Migrate

`CustomFormMigrator.MigrateAsync` :
1. Essaie `ExportCanvasAppPackageAsync` → 404 sur 6 endpoints
2. Fallback : `ExportCanvasAppMsappAsync` (GET raw msapp) → marche
3. Rewriter → marche, produit msapp rewriten correctement
4. Essaie `ImportCanvasAppPackageAsync` → skipped car pas de zip package
5. Sauvegarde sur disque + message au user pour import manuel via
   Power Apps Studio (Customize forms sur target list → File → Open)

### Pour débloquer (prochain palier)

Il faut soit :
- **A.** Récupérer du user un **HAR complet de l'export** (avec le clic
  Export — la capture actuelle ne montre que la page) → l'URL exacte +
  body + audience nous permet de copier le format MS attend.
- **B.** Utiliser l'**internal endpoint** `tenant.api.powerplatform.com`
  avec la nouvelle audience `api.powerplatform.com` (à coder dans
  `PowerPlatformAuth` → nouveau `GetPowerPlatformApiTokenAsync` avec
  scope `api.powerplatform.com/.default`).
- **C.** Accepter le workflow rewrite + import manuel (30s par formulaire)
  comme deliverable final.

### Côté auth (custom-form a forcé une refonte)

Le custom-form-migration nous a forcé à unifier le MSAL :
- `PowerPlatformAuth` (singleton) tient un MSAL `IPublicClientApplication`
- Une méthode `Configure(clientId, tenantId)` permet de re-router vers
  l'app reg de l'utilisateur (poussée par `ConnectionViewModel` au démarrage)
- `PnPContextProvider` accepte un `ISharePointTokenProvider` optionnel.
  Quand fourni (= PowerPlatformAuth via DI), il utilise `SharedMsalAuthProvider`
  pour router toutes les calls SP REST par le MÊME MSAL que les calls BAP/PP →
  **un seul popup pour tout** au lieu d'un par scope-family.

⚠ Contrainte : l'app reg de l'utilisateur DOIT avoir les permissions
Power Platform en plus de SP (sinon AADSTS650057 sur la première call BAP).
Permissions requises sur l'app reg :
- Office 365 SharePoint Online → `AllSites.FullControl` (delegated)
- Microsoft Graph → `Sites.Read.All` (delegated)
- Power Apps Resource Provider (`0e0bf3cc-...`) → `user_impersonation`
- PowerApps Service (`475226c6-...`) → `User`
- (optionnel) Dataverse (`00000007-...`) → `user_impersonation`

---

## Issues connues / pré-existantes

- **Site columns `PA_PublicationDate` / `PA_Thematic`** échouent à la création
  cross-tenant (probablement deps tenant-spécifiques). Warning seulement.
- **Pages modernes** : code écrit dans `App.Workers.Pages` mais jamais validé
  end-to-end. Probablement des bugs.
- **Sub-sites** : option dans l'UI mais path d'exécution pas testé sérieusement.
- **Custom-form auto-import** : bloqué côté MS API publique (voir section dédiée).

---

## Ce qu'il faut savoir avant de relancer Claude

Conversation en cours = très longue. Si tu reprends sur un autre PC, dis-lui :

> "Je reprends LINKK depuis un autre PC. Lis HANDOFF.md pour le contexte.
>  Mon prochain objectif : [X]."

Le fichier `CLAUDE.md` (s'il existe) contient les règles long-terme.
Sinon Claude infère du code + git log + ce HANDOFF.

### Logs en temps réel pendant dev

```bash
tail -F "$HOME/Library/Application Support/LINKK/logs/linkk-$(date +%Y%m%d).log" \
  | grep -E "WRN|ERR|copied=|CSOM AddItem|Multi-list:"
```

### Run + monitor combo via Claude Code

Claude utilise `Monitor` pour streamer les events filtrés du log pendant
les sessions debug. Filtre type qui marche :
```
"WRN|ERR|copied=|FORMS|Source item raw JSON|CSOM AddItem|simpleFields=|Multi-list:|Reset ContentTypes"
```

---

## Commits récents (contexte)

```
864fa5b Toast: switch to DockPanel so long messages wrap instead of clipping
61f3066 Cross-tab nav: Power Platform → SP migration → return to Power Platform
d6b78e5 Provision modern SP sites from Connections tab + unify auth clientId
d57b218 GitHub Actions: on-demand cross-platform build
449ce0e POC: Power Platform tenant browsing + cross-env solution migration
10a3222 Migration wizard: 4 steps with global Mode + ItemsMapping step
a791dc8 Item-level Skip policy + idempotent mapping persistence
6f93cb4 modif per item
f090120 ShareGate-style ItemsOnly mode + per-list mapping fix + HANDOFF.md
c50a38c Skip incompatible special field types + always reset source context
```
