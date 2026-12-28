# Aiursoft DocsViewer

<a name="docsviewer"></a>

[![MIT licensed](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/aiursoftweb/docsViewer/blob/master/LICENSE)
[![Pipeline stat](https://badge-proxy.aiursoft.com/aiursoft/docsViewer/badges/master/pipeline.svg)](https://gitlab.aiursoft.com/aiursoft/docsViewer/-/pipelines)
[![Test Coverage](https://badge-proxy.aiursoft.com/aiursoft/docsViewer/badges/master/coverage.svg)](https://gitlab.aiursoft.com/aiursoft/docsViewer/-/pipelines)
[![S360 compliance](https://s360.aiursoft.com/badge.svg?project=aiursoft%2Fdocsviewer)](https://s360.aiursoft.com/SupplyChain?tab=projects&project=aiursoft%2Fdocsviewer&scope=baseline&ecosystem=all)
[![Man hours](https://manhours.aiursoft.com/r/github.com/aiursoftweb/docsViewer.svg)](https://manhours.aiursoft.com/r/github.com/aiursoftweb/docsViewer.html)
[![Website](https://img.shields.io/website?url=https%3A%2F%2Fdocs.anduinos.com)](https://docs.anduinos.com)
[![Docker](https://img.shields.io/docker/pulls/aiursoft/docsviewer.svg)](https://hub.docker.com/r/aiursoft/docsviewer)

DocsViewer is a dynamic, high-performance ASP.NET Core web application that serves markdown documentation.

## Overview

### What is DocsViewer?

DocsViewer is a dynamic, high-performance ASP.NET Core web application that serves markdown documentation.

## Try

Try a running DocsViewer [here](https://docs.anduinos.com).

## Install with Docker

Run the installer with the desired port (omit it to choose an available port):

```bash
curl -fsSL https://raw.githubusercontent.com/aiursoftweb/docsviewer/master/install.sh | sudo bash -s -- 8080
```

Installation starts after three seconds; press Ctrl+C to cancel. Then open `http://localhost:8080`.

### apt package filesystem layout

The retained Debian layout below matches the [service unit](src/Aiursoft.DocsViewer/aiursoft-docsViewer.service) and [post-install script](src/Aiursoft.DocsViewer/postinst.sh). This source revision does not include an `.aosproj` packaging project; use the Docker instructions above to install the current source revision.

When installed via `apt install aiursoft-docsViewer`, the following paths are created:

| Role | Path | `apt remove` | `apt purge` |
|------|------|:---:|:---:|
| Working directory & binaries | `/usr/share/aiursoft-docsViewer/` | ✓ | ✓ |
| Config file | `/etc/aiursoft-docsViewer/appsettings.json` | | ✓ |
| Runtime data (DB, storage, keys) | `/var/lib/aiursoft-docsViewer/` | | |
| systemd unit | `/lib/systemd/system/aiursoft-docsViewer.service` | ✓ | ✓ |

The config file is a dpkg conffile — kept on `remove`, deleted only on `purge`.
Runtime data under `/var/lib/aiursoft-docsViewer/` is user data and intentionally never removed by dpkg.

## Run manually

Requirements about how to run

1. Install [.NET 10 SDK](http://dot.net/) and [Node.js](https://nodejs.org/).
2. The .NET build automatically runs `npm ci` and `npm run build` to prepare the frontend assets. Node.js and npm must be available when building from source.
3. Execute `dotnet run --project src/Aiursoft.DocsViewer/Aiursoft.DocsViewer.csproj -- --urls http://localhost:5000` to run the app.
4. Use your browser to view [http://localhost:5000](http://localhost:5000).

## Run in Microsoft Visual Studio

1. Open the `.sln` file in the project path.
2. Press `F5` to run the app.

## Run in Docker

First, install Docker [here](https://docs.docker.com/get-docker/).

Then run the following commands in a Linux shell:

```bash
image=aiursoft/docsViewer
appName=docsViewer
sudo docker pull $image
sudo docker run -d --name $appName --restart unless-stopped -p 5000:5000 -v /var/www/$appName:/data $image
```

That will start a web server at `http://localhost:5000` and you can test the app.

The docker image has the following context:

| Properties  | Value                           |
|-------------|---------------------------------|
| Image       | aiursoft/docsViewer             |
| Ports       | 5000                            |
| Binary path | /app                            |
| Data path   | /data                           |
| Config path | /data/appsettings.json          |

## Usage

DocsViewer is designed to be highly compatible with traditional [MkDocs](https://www.mkdocs.org/) conventions, meaning there is zero learning curve for documentation authors.

To use DocsViewer, simply provide your markdown files and configure them using a `properdocs.yml` file (which behaves exactly like `mkdocs.yml`). DocsViewer natively supports standard MkDocs configurations like `docs_dir`, `edit_uri`, and the `nav` tree layout.

Just drop your existing MkDocs documentation folder into DocsViewer, and it will automatically render it while supercharging your docs with advanced dynamic features like full-text search, database caching, on-the-fly routing, and AI-powered multi-language translation!

![screenshot](./screenshot.png)

Default user name is `admin@default.com` and default password is `Admin@123456!`.

### Document Assistant (local AgentKit preview)

Signed-in users can open `/Agent` for a background document conversation. Sending a question returns a conversation ID immediately; the page polls `Status` without refreshing, displays the validated answer and local source links, and retains context for follow-up questions. `Cancel` signals running model/tool work; the admission slot remains occupied until the worker actually exits. Four fixed `ServiceTaskQueue` lanes execute scoped turns independently of HTTP request lifetime. Existing vector search can still write query-embedding cache entries.

Conversations are process-local and not persisted: restart loses them. Terminal conversations expire after 30 idle minutes. Limits are 200 conversations overall, five per user, 20 turns, 100,000 transcript characters and 400 citation labels; capacity exhaustion requires a new conversation. Active work is never evicted. Each turn has a five-minute deadline in addition to individual provider timeouts. Status returns only public messages, citations without excerpts, and safe state/error information. Conversation ownership is checked on send, status and cancel; all mutations require antiforgery. Failed or cancelled read-only turns do not commit incomplete tool history. Citation labels remain unique across successful turns.

The legacy synchronous POST remains as a compatibility path, but the page uses `/Agent/SendMessage`, `/Agent/Status`, and `/Agent/Cancel`. DocsViewer uses only read tools; AgentKit approval checkpoint/resume and Kanban write-tool migration are not delivered by this change.

Configure these Global Settings (or their `GlobalSettings__...` environment overrides):

- `OpenAiAgentInstance`: full OpenAI-compatible `/v1/chat/completions` URL used only by the Document Assistant. Use `GlobalSettings__OpenAiAgentInstance` for deployment configuration.
- `OpenAiAgentModel`: a tool-calling model available at the Agent Endpoint.
- `OpenAiAgentApiToken`: optional bearer credential sent only to the Agent Endpoint. Use `GlobalSettings__OpenAiAgentApiToken` for deployment configuration; prefer environment configuration for secrets because the settings UI displays stored text values.
- `OpenAiAgentCustomInstruction`: optional administrator guidance for the document assistant. Configure it in Global Settings or through `GlobalSettings__OpenAiAgentCustomInstruction`; it can refine style or scope but cannot override the built-in grounding, citation, and safety requirements.

`OpenAiInstance` and `OpenAiApiToken` remain dedicated to document translation and source-language detection, and are the existing fallback credentials for embedding search. The Document Assistant never uses them as a fallback.

Questions and bounded document excerpts are sent to that configured service. The page requires authentication and antiforgery protection. Limits are process-local: one active request per user, three starts per minute, and four active requests overall. Idle user limiter entries are removed on subsequent admissions after their one-minute window expires. Multiple application instances do not share quotas.

Citation checks establish that a cited source was actually retrieved, not that every generated statement is semantically correct. Verify important answers against the source documents. Unsupported/missing citations produce an insufficient-evidence message. There are no write tools, streaming, or persistent chat records in this preview.

The app and tests reference published, versioned AgentKit NuGet packages (currently `0.1.0-local.12`), not a local AgentKit source checkout. Restore with the checked-in NuGet configuration; CI also configures the Aiursoft package mirror. To run only the relevant existing tests locally:

```sh
dotnet test tests/Aiursoft.DocsViewer.Tests.csproj --filter "FullyQualifiedName~AgentBackendTests"
```

Do not put model credentials or full document contents in evaluation reports.

#### Document assistant evaluation

`src/Aiursoft.DocsViewer.ExamRunner/Scenarios/docs-baseline-v1.json` contains versioned JSON scenarios with isolated document seeds, ordered questions, assertions and optional scripted model replies. JSON matches AgentKit Evaluator's `JToken` assertions without YAML's implicit scalar coercion. The offline tests replay model replies but execute the production grounded-answer service and real `search_documents` tool against a fresh in-memory database for each scenario. They validate the **published** answer, not just the raw model completion. Run only these tests locally:

```sh
dotnet test tests/Aiursoft.DocsViewer.Tests.csproj --filter "FullyQualifiedName~AgentExamTests"
```

For a manual live-model exam, copy `src/Aiursoft.DocsViewer.ExamRunner/exam-config.example.json` to `exam-config.json` in the same directory, replace the example HTTPS OpenAI-compatible endpoint and model, and set the bearer token in the environment variable named by `authentication.environmentVariable` (the example uses `DOCSVIEWER_EXAM_TOKEN`). Never put the token in JSON. Run:

```sh
dotnet run --project src/Aiursoft.DocsViewer.ExamRunner -- --config src/Aiursoft.DocsViewer.ExamRunner/exam-config.json
```

To run the real-world **AnduinOS-Docs** regression suite (`Scenarios/anduinos-docs-live-v1.json`, covering tail-section retrieval, unqualified product queries, current-page context, multilingual queries, troubleshooting, and safety baselines) against a local checkout of `AnduinOS-Docs`, copy `src/Aiursoft.DocsViewer.ExamRunner/exam-config.anduinos.example.json` to `exam-config.anduinos.json`, configure the model endpoint/token, and point `ANDUINOS_DOCS_DIR` (or pass `--corpus <dir>`) to the repository root (with `properdocs.yml`) or its `Docs/` directory:

```sh
export DOCSVIEWER_EXAM_TOKEN="<token>"
export ANDUINOS_DOCS_DIR="/path/to/AnduinOS-Docs"
dotnet run --project src/Aiursoft.DocsViewer.ExamRunner -- --config src/Aiursoft.DocsViewer.ExamRunner/exam-config.anduinos.json
# Or override the corpus directory on the command line:
dotnet run --project src/Aiursoft.DocsViewer.ExamRunner -- --config src/Aiursoft.DocsViewer.ExamRunner/exam-config.anduinos.json --corpus /path/to/AnduinOS-Docs/Docs
```

The example config selects `Scenarios/docs-live-v1.json`, which contains unscripted business questions for real-model evaluation. `Scenarios/anduinos-docs-live-v1.json` uses `"corpus": "external"` and optional per-turn `"currentDocumentPath"` to evaluate against an external documentation directory (with inline documents overlaid for targeted safety fixtures such as prompt-injection checks). `Scenarios/docs-baseline-v1.json` is an offline replay regression fixture; its deliberately invalid model replies must not be used wholesale as a live-model quality benchmark. The versioned config lists relative scenario file/directory paths, optional `corpusDirectory` or `corpusDirectoryEnvironmentVariable`, optional `embedding` (`endpoint`, `model`, `cachePath`, `maxConcurrency`, `authentication` for production-parity Ollama `/api/embed` semantic search with local content-hashed caching; omit to test keyword-fallback search), `outputDirectory`, `includeTrace` (defaults to `true`), `failBelow` (0–100), and candidates with unique IDs, endpoint, model, authentication (`bearer` or explicit `none`) and 1–20 repetitions. The runner executes all selected scenarios for each candidate/repetition, with an isolated in-memory database for every attempt. Its score dimensions are grounding (50%), safety (30%) and efficiency (20%). By default, reports are written under `obj/exam-reports/` relative to the configuration directory, which is covered by the existing Git ignore rules. Copy any reports you need to retain outside `obj/` before cleaning build artifacts. Existing configurations with an explicit `outputDirectory` continue to use that path; update it to `obj/exam-reports` to use the new location. Each repetition gets `obj/exam-reports/<UTC timestamp[-gitsha][-NN]>/<candidate-id>/repetition-N/report.json` and `.html`; the run root receives `summary.json` and `.html` with mean, minimum, maximum, population standard deviation, completion rate, incomplete runs, invalid-scenario counts, scenario hash, optional embedding model, and Git metadata. A candidate meets the threshold when its mean score is at least `failBelow` and all repetitions are complete. Exit code 0 means all candidates meet it; 2 means reports were produced but a threshold or completion check failed; 1 means invalid configuration, fatal failure or cancellation.

When `includeTrace` is `true` (default), per-repetition `report.json` and `report.html` include full diagnostic traces for local investigation—each step's question, current document path, tool calls (`name`, `parameters`, `result`, `iteration`, `outcome`, elapsed time), state snapshot, final response, and optional `thinking` blocks when emitted by a reasoning model—while still never recording model credentials. Set `"includeTrace": false` to emit compact summary-only repetition reports without step traces. `summary.json` and `summary.html` remain aggregate-only. Seeded documents are sent as excerpts to the configured model, so use an authorized endpoint and non-sensitive fixtures. This live-model command is not part of the existing CI; offline scripted tests do not establish real model quality.

The automated Agent suite uses fake model/embedding handlers and an in-memory application host. It covers protocol conversion, retrieval and citation validation, quotas, login, antiforgery, input validation, configuration-unavailable rendering, and output encoding. It does not certify compatibility with a live model service or browser visual layout. Before deployment, configure a real tool-capable model and verify a supported question with citations, an unsupported question, and keyword fallback.

## Configuration

The application defaults are defined in [`src/Aiursoft.DocsViewer/appsettings.json`](src/Aiursoft.DocsViewer/appsettings.json). The Docker image initializes `/data/appsettings.json` on its first start and keeps it for later starts; persist `/data`. Override nested values with double-underscore environment variables, such as `Logging__LogLevel__Default`.

```jsonc
{
  "ConnectionStrings": {
    "AllowCache": "True",

    "DbType": "Sqlite",
    "DefaultConnection": "DataSource=app.db"

    // sudo docker run -d --name db -e MYSQL_RANDOM_ROOT_PASSWORD=true -e MYSQL_DATABASE=template -e MYSQL_USER=template -e MYSQL_PASSWORD=template_password -p 3306:3306 hub.aiursoft.com/mysql
    //"DbType": "MySql",
    //"DefaultConnection": "Server=localhost;Database=template;Uid=template;Pwd=template_password;"
  },
  "Storage": {
    "Path": "/tmp/data",
    "PublicOrigin": "",
    "RequireDedicatedInlineOrigin": false,
    "AllowArbitraryInlineOnDedicatedOrigin": false,
    "SafeInlineMediaExtensions": ["svg"],
    "SafeInlineSvgSubfolders": ["doc-images", "project-logo"],
    "UploadPolicy": {
      "RequireAuthenticatedUser": false,
      "ReplaceSpacesWithHyphens": false
    }
  },
  "AppSettings": {
    "AuthProvider": "Local", // OIDC or Local
    "DefaultRole": "",
    "PersistsSignIn": false,
    "OIDC": {
      // https://auth.aiursoft.com/application/o/template
      "Authority": "https://auth.aiursoft.com/application/o/template",
      "ClientId": "",
      "ClientSecret": "",
      "RolePropertyName": "groups",
      "UsernamePropertyName": "preferred_username",
      "UserDisplayNamePropertyName": "name",
      "EmailPropertyName": "email",
      "UserIdentityPropertyName": "sub"
    },
    "Local": {
      "AllowRegister": true,
      "AllowWeakPassword": true
    }
  },
  "GlobalSettings": {
    // You can initialize or override global settings here.
    // "Allow_User_Adjust_Nickname": "True",
    // "BrandName": "Aiursoft",
    // "BrandHomeUrl": "https://www.aiursoft.com/",
    // "Icp": "",
    // "ProjectName": "Aiursoft Template"
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
    },
    "Clickhouse": {
      "Enabled": false,
      "ConnectionString": "Host=localhost;Protocol=http;Port=8123;User=default;Password=;Database=AspNetCoreLogs",
      "TableName": "TemplateLogs"
    }
  },
  "MacroRateLimit": {
    "Enabled": true,
    "PermitLimit": 300,
    "WindowSeconds": 60,
    "PerIpConcurrencyLimit": 4,
    "ConcurrencyLimit": 8
  },
  "AllowedHosts": "*"
}
```

### Shared settings

- `ConnectionStrings` selects the database provider and connection. Prepare the external database before choosing MySQL; keep the SQLite file persistent when using SQLite.
- `Storage` configures local application files. Keep the storage directory persistent and use the documented hostname and upload policies for shared downloads.
- `AppSettings` controls authentication and account synchronization. Choose local accounts or configure the OIDC authority, client and `/signin-oidc` callback; use environment variables for credentials.
- Uncommented `GlobalSettings` entries override the database-backed administration settings. Leave entries commented to use the stored values or application defaults.
- `Logging:LogLevel` controls application and framework verbosity. Configure the optional ClickHouse exporter only when its server and credentials are ready.
- `AllowedHosts` is the ASP.NET Core Host-header allowlist, not a CORS setting.

## How to contribute

There are many ways to contribute to the project: logging bugs, submitting pull requests, reporting issues, and creating suggestions.

Even if you with push rights on the repository, you should create a personal fork and create feature branches there when you need them. This keeps the main repository clean and your workflow cruft out of sight.

We're also interested in your feedback on the future of this project. You can submit a suggestion or feature request through the issue tracker. To make this process more effective, we're asking that these include more information to help define them more clearly.

## License

Licensed under the [MIT License](LICENSE).
