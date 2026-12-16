# ghpmv — GitHub Projects Migrator

`ghpmv` is a CLI that migrates **GitHub Projects V2** between organizations, including Views and Workflows.

Most existing tools (e.g. [timrogers/gh-migrate-project](https://github.com/timrogers/gh-migrate-project)) migrate fields, items and field values. `ghpmv` also uses the GraphQL View mutations for names, layouts, filters and ordered visible fields. Advanced View settings and Workflows can be completed with an **opt-in browser automation module** (Playwright + your own signed-in session):

| Capability | gh-migrate-project | ghpmv |
|---|---|---|
| Fields / items / field values | ✅ | ✅ |
| Draft issues (with author note) | ✅ | ✅ |
| Iteration fields incl. completed iterations | ➖ | ✅ |
| Item order & archived state | ➖ | ✅ |
| Status Updates and organization Project template state | ❌ | ✅ |
| **Views (all layouts, filters, grouping, slicing, roadmap)** | ❌ | ✅ (GraphQL + optional browser automation) |
| **Workflows (auto-add, auto-archive, item state automations)** | ❌ | ✅ (opt-in browser automation) |
| Post-migration verification (`ghpmv verify`) | ❌ | ✅ |

## Migration flow

The following diagram shows how GitHub Enterprise Importer and the main `ghpmv` subcommands work together:

![GitHub Enterprise Importer and ghpmv migration flow](docs/ghpmv-migration-flow.svg)

## Installation

Requires no runtime for the self-contained builds; the portable build and the global tool require the [.NET 10 runtime/SDK](https://dotnet.microsoft.com/download).

### Option 1: Self-contained archive (no .NET required)

Download the archive for your platform from [Releases](https://github.com/SIkebe/ghpmv/releases), verify it against `SHA256SUMS.txt`, extract it and run `ghpmv` (`ghpmv.exe` on Windows):

- `ghpmv-vX.Y.Z-win-x64.zip`
- `ghpmv-vX.Y.Z-win-arm64.zip`
- `ghpmv-vX.Y.Z-linux-x64.tar.gz`

### Option 2: Framework-dependent archive (portable, needs .NET 10)

Download `ghpmv-vX.Y.Z-portable.zip`, extract, and run:

```
dotnet ghpmv.dll --version
```

### Option 3: .NET global tool

```
dotnet tool install -g ghpmv
ghpmv --version
```

> NuGet.org publishing may lag behind GitHub Releases; the release assets are always the source of truth.

## Quick start

Before starting, make sure the target repositories and their issues and pull requests
have already been migrated and are visible to the target account. `ghpmv` migrates
Projects V2 data, not repositories or issue and pull request content. Prepare source
and target tokens with the permissions in [Token permissions](#token-permissions).

```bash
# 1. Export the source project and its mapping templates
ghpmv export --org source-org --project 7 --out ./snapshot --token "$SOURCE_TOKEN"

# 2. Review the generated CSV templates in ./snapshot and fill in target identities.
#    repository-mappings.csv and organization-mappings.csv are always created;
#    team-mappings.csv and user-mappings.csv are included when applicable.
#    Existing mapping files are not overwritten by export.

# 3. Import the snapshot into the target organization
ghpmv import --org target-org --in ./snapshot --token "$TARGET_TOKEN" \
  --repo-mapping ./snapshot/repository-mappings.csv

# 4. Verify using the target project number printed by the import command
ghpmv verify --org target-org --project 12 --in ./snapshot \
  --token "$TARGET_TOKEN" --repo-mapping ./snapshot/repository-mappings.csv
```

Replace `12` with the target project number printed by `ghpmv import`.
Add `--user-mapping`, `--org-mapping`, or `--team-mapping` with the corresponding
generated CSV when that mapping is needed. Use the same mapping files for `import`
and `verify`. Tokens can be passed with `--token`; otherwise `ghpmv` checks the
`GITHUB_TOKEN` and then `GHPMV_TOKEN` environment variables.

`export` replaces each `snapshot.json` only after the new JSON has been written
and closed. If saving fails, the previous snapshot remains available. If CSV
generation fails **after** the snapshot was saved, recover without another API
call, token, or browser session:

```sh
ghpmv mapping-templates --in ./snapshot
ghpmv mapping-templates --in ./snapshot --out ./fresh-templates
ghpmv mapping-templates --in ./exports/12 --in ./exports/34 --out ./exports
```

Only missing CSVs are created. Existing files are preserved and missing candidates
are reported on stderr. Use an empty output directory for fresh copies. For
multiple projects, list each snapshot directory explicitly and supply `--out`.
This command does not check freshness or resume incomplete downloads. `verify`
still reads the target anew.

`verify` reports an overall result and a result for Project, Field, Item, StatusUpdate, View, Workflow, Collaborator, LinkedRepository, and TeamLink:

| Result | Meaning |
|---|---|
| `Match` | Every available category was verified with no material difference. |
| `Mismatch` | At least one migration-owned value differs. |
| `PartialMatch` | No errors, but a non-fatal warning exists (for example, target-only data). |
| `NotVerified` | Required source or target data was not captured, so full equality cannot be established. |
| `NotApplicable` | The category does not apply, such as Team links on a user-owned Project. |

`Mismatch` and `NotVerified` always produce exit code 1. `--fail-on-warning` also fails when warnings exist. Use `--report-json <path>` for the same overall/category results and counts in machine-readable form. `--categories View,Workflow` restricts comparison and target read-back to selected categories; browser automation then opens only the corresponding UI surfaces. Without browser automation, GraphQL-readable View settings are still compared, but UI-only View/Workflow settings and explicit collaborators are reported as `NotVerified`; use `--enable-browser-automation` when verification must prove those areas too. Explicit collaborator capture also requires the browser/token user to access the Project's **Settings → Manage access** page; GitHub requires a project admin or organization owner to [manage access to an organization Project](https://docs.github.com/en/issues/planning-and-tracking-with-projects/managing-your-project/managing-access-to-your-projects).

| Category | Verification coverage |
|---|---|
| Project | Description, README, visibility, closed state, and organization template state. A changed title is informational because import supports title overrides. |
| Field | Field presence/type, select option order/name/color/description, Issue Field description/visibility/linkage, Iteration default duration/start weekday, and individual iteration dates/durations. Missing Iteration configuration is normalized to the uninitialized 0/0 defaults. |
| Item | Counts/types, issue and pull request identity, draft body, field values (including Project and Issue Field multi-select values), active-item order, and archived state. Archived-item order is excluded because GitHub cannot restore it. |
| StatusUpdate | History order, body (including the imported attribution note), status, start date, and target date. |
| View | Name/layout plus GraphQL filter, visible fields/order, grouping, and sorting. Browser mode adds slice, swimlanes, field sums, and roadmap dates/zoom/markers. |
| Workflow | Name/enabled state. Browser mode adds content types, status, filter, and repository. |
| Collaborator | Browser-captured explicit user/team collaborators and roles. Inherited and base-role access is excluded. |
| LinkedRepository | Linked repository identities after repository mapping. |
| TeamLink | Linked Team identities after Team mapping. Missing links are errors; target-only links are warnings and are not removed. This is separate from explicit Team collaborators and roles. |

Insights charts, item/field-value history, and inherited/base-role access are not verified.

### Token permissions

This section covers the normal migration commands: `export`, `import`, and `verify`. You do **not** need permission to create repositories, Issues, or pull requests for a normal Project migration; move or create the target repositories separately before running `ghpmv import`.

Use separate source and target tokens when the resource owners or accounts differ. The source token only needs the `export` permissions. The target token needs the union of the `import` and `verify` permissions.

#### Classic PATs

GitHub documents `read:project` for Project queries and `project` for queries and mutations. The classic `repo` scope is only needed when the migration must access private repository content; it grants broad read/write repository access, so prefer fine-grained PATs when practical. See [Using the API to manage Projects](https://docs.github.com/en/issues/planning-and-tracking-with-projects/automating-your-project/using-the-api-to-manage-projects#authentication) and [Scopes for OAuth apps](https://docs.github.com/en/apps/oauth-apps/building-oauth-apps/scopes-for-oauth-apps).

| Command | Classic PAT scopes |
|---|---|
| `ghpmv export` | `read:project`. Organization-owned Projects also need `read:org` to read linked Teams and organization Issue Field definitions. Add `repo` when the source Project contains items or linked repositories from private repositories. |
| `ghpmv import` | `project`. Organization-owned Projects also need `read:org` for Team/organization resolution; use `admin:org` instead when the snapshot contains Issue Fields because import creates or updates organization Issue Field definitions. Add `repo` when resolving private target repositories or writing Issue Field values (`public_repo` is sufficient when every affected repository is public). |
| `ghpmv verify` | `read:project`. Organization-owned Projects also need `read:org` to read linked Teams and organization Issue Fields. Add `repo` when the target Project contains items or linked repositories from private repositories. |

Authorize the token for organizations or enterprises that require SSO, including SAML- or OIDC-backed environments.

#### Fine-grained PATs

Use fine-grained PATs only for **organization-owned** Projects. GitHub lists access to Projects owned by a user account as a current [fine-grained PAT limitation](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens#fine-grained-personal-access-token-limitations); use a classic PAT for `--owner-type user`.

Create each fine-grained token for the organization that owns the source or target Project. Grant repository access to every repository that can appear as a Project item or linked repository; selecting all repositories for that resource owner is the simplest option during a migration. See GitHub's [Permissions required for fine-grained personal access tokens](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens).

| Command | Fine-grained PAT permissions |
|---|---|
| `ghpmv export` | **Organization permissions → Projects: Read-only** and **Members: Read-only** when linked Teams are present. Add **Organization permissions → Issue Fields: Read-only** when the Project contains organization Issue Fields. **Repository permissions → Metadata: Read-only**, plus **Issues: Read-only** and **Pull requests: Read-only** for private repositories that contain project items. |
| `ghpmv import` | **Organization permissions → Projects: Read and write** and **Members: Read-only** to resolve and link Teams. When the snapshot contains organization Issue Fields, add **Organization permissions → Issue Fields: Read and write** for their definitions and **Repository permissions → Issues: Read and write** for their values. **Repository permissions → Metadata: Read-only**; add **Contents: Read and write** for linked repositories, plus **Issues: Read-only** and **Pull requests: Read-only** for private repositories referenced by `--repo-mapping` or auto-add workflows. |
| `ghpmv verify` | Same as `ghpmv export` for the target project. |

GitHub supports [pre-filled fine-grained PAT creation URLs](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens#pre-filling-fine-grained-personal-access-token-details-using-url-parameters). Replace `SOURCE_ORG` or `TARGET_ORG` before opening these templates:

```text
# Export an organization Project
https://github.com/settings/personal-access-tokens/new?name=ghpmv-source-export&description=Export+an+organization+Project+with+ghpmv&target_name=SOURCE_ORG&expires_in=30&organization_projects=read&metadata=read

# Import and verify an organization Project
https://github.com/settings/personal-access-tokens/new?name=ghpmv-target-import&description=Import+and+verify+an+organization+Project+with+ghpmv&target_name=TARGET_ORG&expires_in=30&organization_projects=write&metadata=read
```

Append only the permissions needed for the selected migration path: `&issues=read&pull_requests=read` for private repository items, `&issue_fields=read` for exporting or verifying organization Issue Fields, `&issue_fields=write&issues=write` when importing their definitions and values, `&contents=write` when importing linked repositories, and `&members=read` when reading or resolving linked Teams or Team collaborators. GitHub's [fine-grained PAT permission matrix](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens#organization-permissions-for-issue-fields) identifies **Issue Fields** as a separate organization permission. The URL cannot select **Repository access**; after opening it, select every repository used by Project items, linked repositories, or Workflows. Review the pre-filled values and adjust the expiration if required by organization policy before generating the token.

GitHub does not publish fine-grained PAT requirements for each Projects GraphQL mutation. The **Contents: Read and write** requirement for `linkProjectV2ToRepository` is based on ghpmv's live GitHub testing: read-only Contents access was insufficient. GitHub separately documents a Contents permission for GitHub App installation tokens when `createProjectV2` links a repository, but that guidance is not PAT-specific and does not document `linkProjectV2ToRepository`.

GitHub permissions are still enforced in addition to token permissions: the token owner must be allowed to read the source project and referenced repositories, and must be allowed to create or edit the target project. [Changing an organization Project's visibility](https://docs.github.com/en/issues/planning-and-tracking-with-projects/managing-your-project/managing-visibility-of-your-projects) requires an organization owner or project admin, and an organization can restrict the operation to owners; import skips the visibility mutation when the target already matches the snapshot.

When a snapshot contains organization Issue Fields, the authenticated target user must be an organization administrator in addition to having `admin:org` or fine-grained **Issue Fields: Read and write**. GitHub documents this role requirement for [creating organization Issue Fields](https://docs.github.com/en/rest/orgs/issue-fields#create-issue-field-for-an-organization); GEI Migrator access and token scopes do not replace it. [Linking a Project to a Team](https://docs.github.com/en/issues/planning-and-tracking-with-projects/managing-your-project/adding-your-project-to-a-team) requires an organization owner, or a Team maintainer who also has admin access to the Project; import preflights both sides before writing. Importing collaborators also requires permission to manage the target Project, and linked/private repository data still requires access to each mapped target repository.

> `ghpmv setup --fixture` is a maintainer/test command, not a migration prerequisite. It creates a demo repository, Issues, a pull request, and a Project, so it intentionally needs broader permissions. See [Fixture credentials](#fixture-credentials-maintainers-only).

`--repo-mapping` / `--user-mapping` / `--org-mapping` / `--team-mapping` map repositories, user logins, organizations, and linked Teams across deployments. Repository, organization, and Team mappings use the `source,target` header; Team rows use `organization/slug` on both sides. A blank Team target keeps the slug in the import destination organization; fill the target for a renamed Team. User mappings use GitHub Enterprise Importer's mannequin reclaim header (`mannequin-user,mannequin-id,target-user`); the mannequin ID is ignored. `ghpmv export` generates `repository-mappings.csv`, `organization-mappings.csv`, `team-mappings.csv` when links exist, and `user-mappings.csv` when users are present. Existing files are never overwritten. Team preflight runs before any Project write and rejects malformed or missing targets, many-to-one mappings, unreadable or non-administerable Teams, and existing Projects the token cannot update. During browser-assisted import, filter values are mapped structurally as before. Pass the same mappings to `ghpmv verify`.

Run `ghpmv requirements --in <snapshot-directory>` after export to calculate target capabilities without a token; pass `--owner-type user` for a user-owned target so organization-only Team requirements are reported as not applicable. It reports organization, Project, and Team administrator gates plus per-repository read/write/linked/Auto-add requirements from `snapshot.json`. `ghpmv import` repeats the analysis and performs read-only preflight before any Project, item, status, or browser write: organization Issue Field capability must return the expected validation-only response, every required repository must be mapped and visible, write operations require a writable repository role, and linked/Auto-add repositories must belong to the target owner.

### More import/export options

```bash
# Export ALL projects of the org at once (one snapshot per project under <out>/<number>/)
ghpmv export --org source-org --out ./snapshots            # add --include-closed to include closed projects
ghpmv import --org target-org --in ./snapshots/7           # then import each snapshot individually

# Import into an EXISTING project (fields/items are merged; the project keeps its title)
ghpmv import --org target-org --in ./snapshot --project-number 42 \
  --repo-mapping ./snapshot/repository-mappings.csv

# Create the project under a different title
ghpmv import --org target-org --in ./snapshot --project-title "Roadmap (migrated)"
```

`--project-number` is mutually exclusive with `--on-conflict` and `--project-title`.

> [!IMPORTANT]
> From the start of `import` until it finishes (including any interruption and resume), do not create other Draft Issues in the target Project using the same GitHub account, whether through the UI, automation, or another token. ghpmv scans existing Draft IDs once per run. If a create response is lost, it cannot distinguish another identical Draft created by that account from its own. Drafts created by other accounts are excluded using the [recorded creator ID](docs/DIAGNOSTICS.md#draft-issue-recovery).

Existing Iteration fields are merged by exact title. Matching iterations retain their **target IDs** while adopting the snapshot's dates and durations; missing iterations are added, and target-only active/completed iterations are preserved. Default duration and start weekday follow the snapshot. An uncaptured configuration is left unchanged, and an uninitialized snapshot does not clear an initialized target schedule (a warning is reported). Verification still reports target-only iterations as differences from the snapshot.

When a project with the same title already exists, `--on-conflict` controls the entire import:

| Value | Result | Existing project changes |
|---|---|---|
| `fail` (default) | Exits with an error | None |
| `skip` | Exits successfully with `result=skipped` | None; items, fields, metadata, collaborators, linked repositories, views, and workflows are not imported |
| `update` | Exits successfully with `result=updated` | Applies the snapshot, including items and browser-assisted views/workflows when enabled |

Creating a new project emits `result=created`. The result line also includes the target project number for machine-readable automation, for example `result=skipped project=42`.

### Recovering from an ambiguous mutation result

If a create mutation may have succeeded but its result is unknown, `ghpmv` stops automatic retries to avoid duplicates. This also applies to Iteration configuration updates that add new iterations: resumption rereads the target and reuses any newly created IDs. Inspect the target before resuming with the **same snapshot and import logs**. Use `--on-conflict update` for a project created by an interrupted import, or the same `--project-number` when updating an existing project. Do not delete pending operation records to force a retry.

Pending Project deletions are **not authorized by resume state**. Automatic fixture cleanup can delete only the exact Project created by the same importer instance. After an interruption, ghpmv stops without deleting an existing Project and preserves the records. Independently verify the reported node ID on the **target GitHub host**, then explicitly authorize only that ID with `--confirm-delete-pending-project PVT_...` on the same `ghpmv import` or `ghpmv setup --fixture` command. This is a destructive recovery option, not a normal migration requirement; do not copy an ID from an untrusted resume file without checking it. An already absent Project needs no deletion authorization.

See [Recovery and resume rules](docs/DIAGNOSTICS.md#recovery-and-resume) for reconciliation, Status Update restrictions, and uninitialized Iteration handling.

`resume-state.db` in the snapshot directory is the authoritative resume state. Supported legacy `import-log.json` and `project-import-log.json` files are validated and migrated together on first use. Once the database exists, JSON is never used as a fallback. Keep the database with the snapshot and mappings; deleting it can lose pending operations and cause duplicates. Use a local filesystem, not a network share or an actively synchronized folder. Imports sharing a directory are mutually exclusive.

Import automatically upgrades version 1 databases to version 2 in a single transaction, preserving log revisions. Older binaries cannot resume an upgraded database. If you need a pre-upgrade backup, copy the directory while no import is running. Offline `report` can read either version without upgrading it.

### Logging and diagnostics

Start with stderr and `<snapshot-directory>/import-error.json`: they identify the source, destination, failed element and operation, with sanitized API failure details. **Safe API diagnostics are not anonymous logs**; business names and known IDs remain visible.

See the [Logging and diagnostics guide](docs/DIAGNOSTICS.md) for output examples, file/schema tables, correlation diagrams, capture states and privacy limits.

#### HTML reports

`ghpmv report --input <file> [--output <file.html>] [--overwrite] [--language en|ja]` converts `import-error.json`, `verify --report-json` output, `import-log.json` or `project-import-log.json` into a self-contained HTML report with a conclusion, suggested checks, analysis and expandable evidence. It works offline without external scripts. The input type is detected automatically; the output defaults to the input path with `.html` and must differ from the input. Existing output files are protected unless `--overwrite` is explicitly supplied. Reports are staged in a temporary file before publication, so a failed generation does not truncate the previous output. Each report contains both English and Japanese; switch instantly with the **English | 日本語** buttons in the header. `--language ja` only selects the initial language (default: `en`). Headings, conclusions, suggested checks and labels are translated; recorded messages, names and evidence are shown as recorded. Failure reports explain in plain language which import step stopped (for example, `importing-items` = adding issues, pull requests and drafts and applying their values), which steps finished and which did not start.

```powershell
ghpmv report --input .\snapshot\import-error.json
ghpmv report --input .\verify-result.json --output .\reports\verification.html --language ja
ghpmv report --input .\snapshot\resume-state.db --log item --overwrite
ghpmv report --input .\snapshot\resume-state.db --log project --language ja --overwrite
```

For `resume-state.db`, `--log item` (the default) or `--log project` selects the committed state to report. Outputs default to `import-log.html` or `project-import-log.html`. This offline command reads SQLite directly without requiring a JSON export or changing the database. Reports include the source database, revision, and generation time; they are diagnostic snapshots, not resume files.

HTML reports are also written automatically, so the `report` command is only needed to regenerate one or to choose another output path or initial language:

- After a successful or failed `import`, committed item/project state is exported to `import-log.json` and `project-import-log.json`, with corresponding HTML reports. Failed imports also produce `import-error.html`.
- When `verify` runs with `--report-json <path>`, the HTML is written beside it with the `.html` extension.

Automatic reports overwrite the previous automatic report with the same name and the path is printed to stderr as `HTML report: <path>`. A failure to write an HTML report is only a `warning:` and never changes the exit code or stdout. A successful import that deletes `import-error.json` also deletes `import-error.html`. Use `--no-html-report` on `import` or `verify` to disable automatic HTML output.

JSON export failures are also warning-only and do not roll back a committed checkpoint. HTML is generated independently from the same DB snapshot even if JSON cannot be written. An existing export may be stale after a warning or abrupt termination; regenerate from the database, not from that export. `--no-html-report` does not disable SQLite commits or JSON exports. New diagnostic JSON exports are marked as such and cannot be used to recreate a missing database.

Verification reports separate errors, warnings and coverage gaps. Failure reports show exceptions, cleanup failures and a progress timeline. Resume reports identify unconfirmed operations and incomplete item stages without equating a pending write with a failed write. Missing completion or warning flags remain **Unknown**, not "No". A resume report cannot prove that the whole migration is complete; verify the target separately.

`NotVerified` categories are failures, matching the CLI's nonzero exit regardless of `--fail-on-warning`. Compound failures show the first concrete recorded failure alongside cleanup failures without claiming a root cause. Resume-log save failures receive a prominent warning because persisted state may lag actual target writes. Field-value failure contexts expose field names and operations, but cannot supply reasons missing from the log. Unsupported item-log schema versions are rejected; unversioned legacy files are labeled with a compatibility caution.

Search and state filters apply to all detail tables, including expanded evidence; visible row counts and reset controls make the scope explicit. The conclusion and summary always refer to the complete input, not the filtered subset. Each report includes the complete source JSON, so it contains the same business data and diagnostic details as that file: review before sharing. It never loads referenced files, changes resume state or accesses GitHub. Sensitive API JSONL files are intentionally not supported.

#### Sensitive API diagnostics (explicit opt-in)

`export`, `import`, `verify` and API operations under `setup` accept `--allow-sensitive-diagnostics` for that invocation only. It writes eligible failed API response bodies to a separate `ghpmv-sensitive-api-<unique-id>.jsonl` in the **current working directory**, after a warning; ordinary API diagnostics stay sanitized. These files may contain secrets and must be reviewed before sharing. See [capture policy and file handling](docs/DIAGNOSTICS.md#capturing-raw-api-responses-explicitly).

##### Joining ordinary and sensitive diagnostics

Match **`runId` + `attemptId`**, using the report's `sensitiveDiagnosticsFile` and capture states. A file can exist without containing the final attempt's response. See the [correlation walkthrough and diagrams](docs/DIAGNOSTICS.md#correlating-diagnostics); do not rely on timestamps or GitHub's optional `requestId` alone.

### User-owned projects

`export` / `import` / `verify` accept `--owner-type user` to migrate projects owned by a user account instead of an organization (URLs use the `/users/<login>/projects/<n>` form):

```bash
ghpmv export --org monalisa   --owner-type user --project 4 --out ./snapshot
ghpmv import --org octocat    --owner-type user --in ./snapshot
ghpmv verify --org octocat    --owner-type user --project 2 --in ./snapshot
```

Project-to-Team links apply only to organization-owned Projects. For user-owned Projects, export writes an empty Team-link list, import performs no Team-link operation, and verify reports TeamLink as `NotApplicable`.

### Full-fidelity Views & Workflows (opt-in browser automation)

View names, layouts, filters and ordered visible fields are imported through GraphQL without browser automation. Grouping, sorting, slicing, field sums, Roadmap display settings and Workflows still require the Projects web UI, so `ghpmv` can supplement the API import with Playwright using **your own browser session**. This is strictly **opt-in**:

```bash
# One-time setup
ghpmv setup --browsers            # installs the Playwright Chromium browser
ghpmv login --expected-login octocat  # fresh interactive sign-in; session saved locally

# Then add --enable-browser-automation to export/import/verify
ghpmv export --org source-org --project 7 --out ./snapshot --enable-browser-automation
ghpmv import --org target-org --in ./snapshot --enable-browser-automation
ghpmv verify --org target-org --project 12 --in ./snapshot --enable-browser-automation
```

Export and verify read exact linked-field identity from GraphQL
`ProjectV2FieldCommon.isIssueField` and the applicable field's `issueField` definition.
This preserves hidden, unset, or same-name fields without browser automation. If the public
field connection fails, `ghpmv` exits without writing or comparing a partial snapshot.

### Cross-account migration (e.g. non-EMU source → EMU target)

Use named browser profiles when the source and target require different accounts:

```bash
ghpmv login --profile source --expected-login SOURCE_LOGIN
ghpmv login --profile target --expected-login TARGET_LOGIN --base-url https://TENANT.ghe.com

ghpmv export --org source-org --project 7 --out ./snapshot \
  --token $SOURCE_TOKEN --enable-browser-automation --browser-profile source

ghpmv import --org target-org --in ./snapshot \
  --token $TARGET_TOKEN --target-base-url https://api.TENANT.ghe.com \
  --browser-base-url https://TENANT.ghe.com \
  --repo-mapping ./snapshot/repository-mappings.csv \
  --user-mapping ./snapshot/user-mappings.csv \
  --org-mapping ./snapshot/organization-mappings.csv \
  --enable-browser-automation --browser-profile target

ghpmv verify --org target-org --project 12 --in ./snapshot \
  --token $TARGET_TOKEN --target-base-url https://api.TENANT.ghe.com \
  --browser-base-url https://TENANT.ghe.com \
  --repo-mapping ./snapshot/repository-mappings.csv \
  --user-mapping ./snapshot/user-mappings.csv \
  --org-mapping ./snapshot/organization-mappings.csv \
  --enable-browser-automation --browser-profile target
```

`ghpmv login` always starts with a fresh browser context instead of loading the profile's
existing cookies. Use `--expected-login` to guard against SSO or another login flow selecting
the wrong account; a mismatch fails without overwriting the profile state.

For GHEC with data residency, point `ghpmv export --base-url` (source) or `ghpmv import`/`ghpmv verify` `--target-base-url` (target) at the tenant API endpoint, e.g. `https://api.TENANT.ghe.com` (a trailing `/graphql` is added automatically). Browser-enabled export/import/verify derives `https://TENANT.ghe.com` from that API URL; `--browser-base-url` can set it explicitly and is rejected when it names a different deployment. `setup --fixture-ui` applies the same derivation and validation to `--api-base-url`. Before browser reads or writes, `ghpmv` also verifies that the selected browser profile is signed in on that host as the same login used by the API token. Cloud API and browser origins must use HTTPS; HTTP is accepted only for loopback test origins. GHEC with data residency is designed to work but requires the manual tenant validation described below.

### Proxies

`ghpmv` uses the standard .NET `HttpClient`, which honors the `HTTPS_PROXY` / `HTTP_PROXY` (and `NO_PROXY`) environment variables by default — no extra configuration is needed behind a corporate proxy.

## Supported environments

| Source | Target | Status |
|---|---|---|
| GitHub.com (non-EMU) | GitHub.com (non-EMU) | ✅ Supported |
| GitHub.com (non-EMU) | GitHub.com (EMU) | ✅ Supported (user mapping to `_shortcode` logins) |
| GitHub.com (EMU) | GitHub.com (EMU / non-EMU) | ✅ Supported |
| GitHub.com | GHEC with data residency (`*.ghe.com`) | ⚠️ Designed to work, **not yet verified** |
| GitHub Enterprise Server (GHES) | any | ❌ Not supported |

Organization projects and user-owned projects (`--owner-type user`) are both supported.

## What ghpmv can migrate today

`ghpmv` migrates Projects V2 configuration and membership after repositories, issues, and pull requests have been moved with GitHub Enterprise Importer or another migration tool. It covers fields, items, values, ordering, archived state, linked repositories, API-backed View migration, and opt-in browser enrichment for advanced View settings and Workflows.

See [Migration scope and limitations](docs/MIGRATION_SCOPE.md) for the complete support matrix, prerequisites, unsupported areas, and browser automation constraints.

## Update check

`export` / `import` / `verify` asynchronously check GitHub Releases for a newer version (2-second timeout; failures are silently ignored; **no telemetry is ever sent**). Opt out with `--no-update-check` or by setting the `GHPMV_NO_UPDATE_CHECK` environment variable.

## Current limitations

The most important constraints are that `ghpmv` does not migrate repositories or Issue / PR metadata, GHES is not supported, and UI automation is opt-in and best effort. See [Migration scope and limitations](docs/MIGRATION_SCOPE.md) for full details.

## Development docs

- [Migration scope and limitations](docs/MIGRATION_SCOPE.md) contains the detailed support matrix, prerequisites, and platform constraints.
- [Logging and diagnostics](docs/DIAGNOSTICS.md) explains error identity, privacy boundaries, correlated response files and recovery with tables and diagrams.
- [Test strategy](docs/TEST_STRATEGY.md) is a Japanese summary of the automated, browser, CI, packaging and manual release validation layers.
- [Manual test plan](docs/MANUAL_TEST_PLAN.md) walks through the GEI + `ghpmv` end-to-end migration validation flow.

`TeamLinkRoundTripTests` creates and deletes disposable Teams in both `GHPMV_TEST_ORG` and `GHPMV_TEST_TARGET_ORG`. A credentialed integration run therefore requires a token whose owner can create and delete Teams in both organizations (normally an organization owner, or a member allowed to create Teams with sufficient Team administration rights), in addition to the Project permissions described above. The REST Team endpoints require `admin:org` on a classic PAT or **Organization permissions -> Members: Read and write** on a fine-grained PAT. Because the suite uses one `GHPMV_TEST_TOKEN` for both organizations, the normal cross-organization setup uses a classic PAT whose owner and scope cover both; a fine-grained PAT can only be used when its resource-owner scope covers every organization the test modifies.

### Fixture credentials (maintainers only)

This section applies only when creating disposable demo/test resources with `ghpmv setup --fixture`. Normal users migrating an existing Project do not run this command.

The fully automated fixture path creates a private organization repository, its initial contents, Issues, a pull request, a Project, and an organization Issue Field. GitHub's [fine-grained PAT permission matrix](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens#repository-permissions-for-administration) lists **Administration: Read and write** for `POST /orgs/{org}/repos`; the same matrix lists [**Issue Fields: Read and write**](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens#organization-permissions-for-issue-fields) for creating and managing organization Issue Fields. The fixture also needs resource owner set to the organization, repository access set to **All repositories**, **Contents: Read and write**, **Issues: Read and write**, **Pull requests: Read and write**, and **Organization permissions → Projects: Read and write**.

Replace `FIXTURE_ORG` before opening this pre-filled fixture token template, then manually select **All repositories**:

```text
https://github.com/settings/personal-access-tokens/new?name=ghpmv-fixture&description=Create+a+disposable+ghpmv+fixture&target_name=FIXTURE_ORG&expires_in=30&administration=write&contents=write&issues=write&pull_requests=write&organization_projects=write&issue_fields=write&metadata=read
```

Those token settings do not override the token owner's organization role, the organization's [repository-creation policy](https://docs.github.com/en/organizations/managing-organization-settings/restricting-repository-creation-in-your-organization), [PAT policy](https://docs.github.com/en/organizations/managing-programmatic-access-to-your-organization/setting-a-personal-access-token-policy-for-your-organization), token approval, or SSO authorization. The authenticated user must be an organization administrator because the fixture creates an organization Issue Field; a classic PAT with `admin:org` does not replace that role. Preflight both endpoints before fixture creation; for the most reliable fully automated path, use an administrator-owned classic PAT with `repo`, `project`, and `admin:org`. If **Administration** or **All repositories** access cannot be granted, have the same administrator create the empty organization repository separately and use a selected-repository fine-grained PAT with the remaining fixture permissions. See the [manual test plan](docs/MANUAL_TEST_PLAN.md#fixture-token-permissions) for the complete fixture workflow.

## License

[MIT](LICENSE) © SIkebe
