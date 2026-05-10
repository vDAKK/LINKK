# LINKK — Handoff / état actuel

> Snapshot pour reprendre le projet sur une autre machine (ou après un break).
> Dernière mise à jour : `2026-05-10 19:55`.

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

## Issues connues / pré-existantes

- **Site columns `PA_PublicationDate` / `PA_Thematic`** échouent à la création
  cross-tenant (probablement deps tenant-spécifiques). Warning seulement.
- **Pages modernes** : code écrit dans `App.Workers.Pages` mais jamais validé
  end-to-end. Probablement des bugs.
- **Sub-sites** : option dans l'UI mais path d'exécution pas testé sérieusement.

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
c50a38c Skip incompatible special field types + always reset source context
f50fbc1 CSOM-based item copy with audit preservation + cross-tenant CT handling
c5aeee1 Harden against PnP.Core 1.15 FORMS bug + UX polish + dock icon sizing
76ef4a6 UI overhaul (Stripe Atlas direction) + PnP.Core 1.15 + Mac dock icon
e9b72eb Phase 7 (cont.): wizard, paging > 5000, pages, sub-sites, branding, groups, views
```

## Changements non commités (au moment du handoff)

```
M src/App.Desktop/ViewModels/MigrationViewModel.cs
M src/App.Desktop/ViewModels/SelectableListItemViewModel.cs
M src/App.Desktop/Views/MigrationView.axaml
M src/App.Workers.MigrationApi/ListCopy/IMultiListCopyService.cs
M src/App.Workers.MigrationApi/ListCopy/ListCopyOptions.cs
M src/App.Workers.MigrationApi/ListCopy/ListCopyService.cs
M src/App.Workers.MigrationApi/ListCopy/MultiListCopyService.cs
```

→ feature "Items Only mode" — à commit avant de switcher de PC.
