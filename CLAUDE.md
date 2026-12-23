# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

HomeYarp is a YARP-based reverse proxy for a home lab. The `HomeYarp.WebServer` project hosts the proxy (via `MapReverseProxy()`), a REST management API at `/api/applications` + `/api/certificates`, an MCP server at `/mcp` mirroring that API as tools, and a Blazor Server UI for managing apps, certificates, and settings — all in one process. Application definitions and certificates are persisted as JSON + PEM files on disk; a custom `IProxyConfigProvider` translates them to YARP `RouteConfig`/`ClusterConfig` and hot-reloads via `IChangeToken` whenever state changes. TLS is supported per-application: offload (proxy terminates) or true L4 passthrough (raw TCP tunnel via SNI peek). Certificates have three sources — manual upload, Internal (HomeYarp generates one and signs it with its own private root CA — see **Root CA**), and ACME (Let's Encrypt) — and the application's `Tls.Source` toggle (`Manual | Internal | External`) lets the app service own the cert lifecycle automatically.

## Commands

```bash
# Build
dotnet build HomeYarp.WebServer.slnx

# Run the proxy (public listener http://localhost:5268; management UI/API/MCP on http://localhost:5269)
dotnet run --project HomeYarp.WebServer/HomeYarp.WebServer.csproj

# Run with watch (hot reload)
dotnet watch --project HomeYarp.WebServer/HomeYarp.WebServer.csproj

# Run tests (HomeYarp.Tests, xUnit v3 + MTP)
dotnet test --solution HomeYarp.WebServer.slnx
```

OpenAPI docs are available at `/openapi` in Development mode. Sample HTTP requests live in `HomeYarp.WebServer/HomeYarp.WebServer.http`.

## Architecture

Clean Architecture targeting .NET 10, four production projects plus a test project:

- **HomeYarp.Domain** — Aggregates: `Application` (with `Routes`, `Cluster`, `Tls`) and `Certificate` (with optional `Acme` or `SelfSigned` metadata block — at most one is set; both null ⇒ manually uploaded). Plus `RouteDefinition` (with optional `Transforms`), `ClusterDefinition` (with optional `HealthCheck` + `HttpRequest`), `DestinationDefinition`, `TlsConfiguration` (`Mode`, `CertificateId`, `Source`), `AcmeMetadata`, `SelfSignedMetadata`, `RootCertificateAuthority` (public CA cert + metadata only — the key never lives in Domain), advanced types (`RouteTransform`, `HealthCheckConfiguration` + `Active`/`Passive`, `HttpRequestConfiguration`), and the enums `TlsMode` (`None | Offload | Passthrough`), `TlsCertificateSource` (`Manual | Internal | External`), `AcmeKeyType`, `CertificateKeyType` (parallel `Ec256/Rsa2048` enums for the two cert sources). No dependencies.
- **HomeYarp.Application** — Use cases, YARP bridge, and TLS routing. Holds `IApplicationRepository` + `ICertificateRepository` (in `Abstractions/`), `ApplicationService` (now also owns auto-managed cert lifecycle for Internal/External sources) and `CertificateService` (also exposes `GetCertificatePemAsync(id)` so the WebServer's download endpoint can serve the public PEM without a private key), `HomeYarpConfigProvider` (the YARP `IProxyConfigProvider`), the `Tls/` namespace (`SniCertificateSelector` — cert callback Kestrel invokes during HTTPS handshake; `TlsPassthroughConnectionHandler` — Kestrel `ConnectionHandler` that peeks the TLS ClientHello SNI and tunnels raw bytes; `TlsClientHelloParser`), the `Acme/` namespace (`AcmeService`, `AcmeRenewalService`, `IAcmeChallengeStore`, `IAcmeAccountStore`, `AcmeOptionsValidator`), and the `SelfSigned/` namespace (`ISelfSignedCertificateService`, `SelfSignedCertificateService`, `SelfSignedRenewalService`). References `Yarp.ReverseProxy`. Depends on Domain only.
- **HomeYarp.Persistance** — `JsonApplicationRepository` stores one file per app at `{DataRoot}/applications/{id}.json` with atomic temp-file rename writes and an in-memory cache. `JsonCertificateRepository` mirrors that pattern with `{DataRoot}/certificates/{id}.json` (manifest) + `{id}.cert.pem` + `{id}.key.pem`. `HomeYarpDbContext` is a thin façade exposing both repos. `JsonStoreOptions` is bound from `HomeYarp:Storage`. `FileRootCaStore` (implements Application's `IRootCaStore`) persists the root CA as `{DataRoot}/ca/root.{cert,key}.pem` (key `0600`, dir `0700`). Depends on Application + Domain.
- **HomeYarp.WebServer** — Composition root. `Program.cs` boots **Serilog** (two-stage: bootstrap logger → `UseSerilog(ReadFrom.Configuration)` → `UseSerilogRequestLogging`), calls `ConfigureHomeYarpKestrel()` (binds the four listeners from `HomeYarp:Listeners`) then wires `AddHomeYarpPersistance` → `AddHomeYarpApplication` → `AddReverseProxy()` + `AddMcpServer()` + Razor Components, and pipes `MapControllers()` + `MapRazorComponents<App>()` + `MapMcp("/mcp")` + `MapReverseProxy()`. Controllers: `ApplicationsController`, `CertificatesController`, `RuntimeController`, `RootCaController` (`/api/ca`: info, root download, install scripts). DTOs in `Dtos/`. MCP tools in `Mcp/` (`ApplicationTools`, `CertificateTools`, `RootCaTools`). `RootCa/RootCaInstallScripts.cs` generates the per-OS installers. `SecurityHeaderTransforms` is registered via `AddReverseProxy().AddTransforms(...)` and hardens the response of **every** proxied route (sets `X-Content-Type-Options: nosniff`, strips `X-Powered-By`, also on error responses) on top of any per-route `Transforms`; frame protection and HSTS are deliberately left to the apps / the edge. See the **Logging** section for the sink configuration and the `{AppId}`/`{AppName}` convention.
- **HomeYarp.Tests** — xUnit v3 + Microsoft.Testing.Platform unit-test project covering all four production projects. Folder layout mirrors the source tree. References all four production projects; `HomeYarp.Application` declares `<InternalsVisibleTo Include="HomeYarp.Tests" />` so internals like `TlsClientHelloParser` are reachable. See the **Testing** section below.

Blazor surface (interactive server, no separate WASM project):
- `Components/App.razor` — root document. `<Routes @rendermode="InteractiveServer" />` makes the whole router globally interactive. Loads MudBlazor 9 + BlazorMonaco assets; **script order is load-bearing**: `_content/BlazorMonaco/jsInterop.js` (sets `var require = { paths }` at the top of its module — that's what Monaco's AMD loader picks up) → `loader.js` → `editor.main.js` → `_content/MudBlazor/MudBlazor.min.js` → **`_framework/blazor.web.js` LAST**. If `blazor.web.js` runs first, the circuit prerenders `JsonEditor` while `window.monaco` is still undefined, BlazorMonaco throws, and the circuit terminates on connect — page renders but inputs never gain focus and typing is invisible. See `tasks/lessons.md` "App.razor script order".
- `Components/Routes.razor` — router with `MainLayout` as default.
- `Components/Layout/{MainLayout,NavMenu}.razor` — shell + sidebar. `MainLayout` hosts the four MudBlazor providers (`MudThemeProvider IsDarkMode="true"`, `MudPopoverProvider`, `MudDialogProvider`, `MudSnackbarProvider`).
- `Components/Pages/Home.razor` (`/`), `Applications.razor` (`/applications`), `ApplicationEdit.razor` (`/applications/new` and `/applications/{Id:guid}`), `Certificates.razor` (`/certificates`), `CertificateUpload.razor` (`/certificates/upload`), `CertificateGenerate.razor` (`/certificates/generate`), `CertificateRequest.razor` (`/certificates/request`), `Settings.razor` (`/settings`). `InstallRootCa.razor` (`/trust` — guided root-CA install page).
- `Components/Shared/JsonEditor.razor` — reusable BlazorMonaco wrapper (vs-dark, JSON language, format-on-paste, line numbers, no minimap). Two-way bound via `Value` / `ValueChanged`. Used by `ApplicationEdit.razor`'s Advanced view; reusable for future "edit the JSON directly" surfaces.
- `Components/Shared/TrustCertificateDialog.razor` — reusable MudDialog with platform-specific snippets (Windows / Debian-Ubuntu / RHEL-Fedora / macOS Keychain / Docker daemon / Docker Desktop / Firefox) for trusting a downloaded cert. Takes `CertSlug` + `PrimaryHost` parameters; opened from the per-row "How to trust this cert" icon on `Certificates.razor` and `Applications.razor` (only shown for self-signed certs — Manual / ACME-issued certs don't need a trust step). `Components/Shared/TrustRootCaDialog.razor` is the root-CA equivalent (download + fingerprint + per-OS steps, links to `/trust`), opened from the **Root CA** button on `Certificates.razor`; with the root installed the per-cert dialog only matters for legacy certs not signed by it.
- `Components/Shared/ProgressLog.razor` — append-only log of step messages from an `IProgress<string>`, used by long-running operations on `ApplicationEdit`, `CertificateRequest`, and `CertificateGenerate`. Styled by `app.css` (`.progress-log*`).
- Pages inject `IApplicationService` / `ICertificateService` directly — UI mutations flow through the same path as the controllers, so the repos' change tokens fire and YARP/the SNI selector rebuild without restart.
- Static assets live under `wwwroot/`: `app.css` (only the few rules MudBlazor doesn't cover — `.page` grid, main/article spacing, `.json-editor-wrap` Monaco sizing, `.progress-log*` — **bare-tag selectors are forbidden** because MudBlazor renders raw `input`/`fieldset`/`label`/etc. internally and a global rule will leak into its components; see `tasks/lessons.md`), `logo.svg`, `favicon.png`.

Dependency flow: `WebServer → Application/Persistance → Domain`. `HomeYarp.Tests` references all four. The solution file (`HomeYarp.WebServer.slnx`) declares all five projects.

## REST API surface

```
GET    /api/applications                       → ApplicationResponse[]
GET    /api/applications/{id}                  → ApplicationResponse | 404
POST   /api/applications                       → 201 + ApplicationResponse | 400 | 409
PUT    /api/applications/{id}                  → 200 + ApplicationResponse | 404 | 400 | 409
DELETE /api/applications/{id}                  → 204 | 404

GET    /api/certificates                       → CertificateResponse[]
GET    /api/certificates/{id}                  → CertificateResponse | 404
GET    /api/certificates/{id}/download         → 200 application/x-pem-file (chain only) | 404
POST   /api/certificates                       → 201 + CertificateResponse | 400 | 409   (manual PEM upload)
POST   /api/certificates/self-signed           → 201 + CertificateResponse | 400 | 409   (HomeYarp-generated)
GET    /api/ca                                 → RootCaResponse (root CA info + PEM, public only)
GET    /api/ca/root                            → homeyarp-root-ca.crt (PEM download)
POST   /api/certificates/{id}/regenerate       → 200 + CertificateResponse | 404 | 409   (self-signed only)
POST   /api/certificates/acme                  → 201 + CertificateResponse | 400 | 409   (Let's Encrypt issue)
POST   /api/certificates/{id}/renew            → 200 + CertificateResponse | 404 | 409   (ACME-managed only)
DELETE /api/certificates/{id}                  → 204 | 404
```

`409` from the application endpoints can mean either name conflict, or — when `tls.source = External` — that ACME isn't configured (`InvalidOperationException` thrown by `AcmeOptionsValidator.EnsureConfigured` is mapped to `Conflict` by the controller). The request body is well-formed; the *server state* blocks it.

Application POST/PUT body:

```json
{
  "name": "grafana",
  "displayName": "Grafana",
  "description": "...",
  "enabled": true,
  "routes": [
    { "routeId": "...", "hosts": ["grafana.home.lan"], "path": "/{**catch-all}", "methods": ["GET","POST"], "order": 0 }
  ],
  "cluster": {
    "loadBalancingPolicy": "RoundRobin",
    "destinations": [{ "name": "primary", "address": "http://192.168.1.50:3000", "host": null }]
  },
  "tls": { "mode": 1, "source": 0, "certificateId": "..." },
  "authorizationPolicy": null
}
```

`tls.mode`: `0` = None, `1` = Offload, `2` = Passthrough. `tls.source`: `0` = Manual (default), `1` = Internal (HomeYarp signs with its root CA), `2` = External (Let's Encrypt). Routes default to `[]`, the `tls` block is optional and defaults to `{ mode: 0, source: 0, certificateId: null }` when omitted. For `source = Internal | External`, `certificateId` is populated *by the service* during create/update — clients shouldn't set it.

Certificate POST bodies:

```jsonc
// Upload (manual)
POST /api/certificates
{
  "name": "home-lan-wildcard",
  "friendlyName": "*.home.lan",
  "certificatePem": "-----BEGIN CERTIFICATE-----\n...",
  "privateKeyPem":  "-----BEGIN PRIVATE KEY-----\n..."
}

// Self-signed
POST /api/certificates/self-signed
{
  "name": "homeassistant-internal",
  "friendlyName": "Home Assistant (internal)",
  "hostnames": ["ha.home.lan", "192.168.1.50", "*.lab.home.lan"],
  "keyType": 0,         // 0 = Ec256 (default), 1 = Rsa2048
  "validityDays": 365   // default 365
}

// ACME (Let's Encrypt)
POST /api/certificates/acme
{
  "name": "cloud-example",
  "friendlyName": "Cloud (Let's Encrypt)",
  "hostnames": ["cloud.example.com"]
}
```

Conflict (`409`) is returned when the `name` collides. Validation problems (`400`) come from `ApplicationService.Validate` (see below), `SelfSignedCertificateService` (empty hostnames, non-positive validity), `AcmeService.IssueAsync` (empty hostnames, wildcards), or `X509Certificate2.CreateFromPem` failures during manual upload.

## MCP server

HomeYarp exposes its full management API as MCP tools over Streamable HTTP at `/mcp`, hosted in the same process as the REST API and Blazor UI. The same management gates that restrict `/api/*` apply to `/mcp`: the local-port gate (`HomeYarp:Listeners:Management` — see the Listeners section) and, optionally, the `HomeYarp:Management:Hosts` allowlist.

**Package:** `ModelContextProtocol.AspNetCore` `2.0.0-preview.1`. Wired in `Program.cs` via `AddMcpServer().WithHttpTransport().WithTools<ApplicationTools>().WithTools<CertificateTools>().WithTools<RootCaTools>()` (explicit registration, no assembly scan) and mapped with `app.MapMcp("/mcp")` alongside the controllers — before `MapReverseProxy()` so the literal endpoint wins over YARP's catch-all. Preview-package gotcha: this version's `McpException` has a message-only constructor (no `McpErrorCode` overload) — if the package is bumped and gains error codes, the tool classes are the place to adopt them.

**Tool classes** live in `HomeYarp.WebServer/Mcp/`:
- `ApplicationTools` — 5 tools: `list_applications`, `get_application`, `create_application`, `update_application`, `delete_application`.
- `CertificateTools` — 9 tools: `list_certificates`, `get_certificate`, `download_certificate_pem`, `upload_certificate`, `issue_self_signed_certificate`, `regenerate_certificate`, `issue_acme_certificate`, `renew_certificate`, `delete_certificate`.
- `RootCaTools` — 1 tool: `get_root_ca` (public CA cert, fingerprint, validity — never the key). 15 tools in total.

Both classes are sealed, constructor-injected (scoped services + non-nullable `ILogger<T>`), and reuse the existing DTOs and mappers from `Dtos/` — the same shapes as the REST API, so the two surfaces stay in lockstep by construction. Tool names are explicit snake_case via `[McpServerTool(Name = "...")]`; every method and parameter carries `[Description]`. Logging mirrors the controllers' structured properties (`{AppId}`/`{AppName}`, `{CertId}`/`{CertName}`) with an "MCP" message prefix instead of "API". Tests live in `HomeYarp.Tests/WebServer/Mcp/`, mirroring the controller tests (happy path + every error branch asserted via `Should.ThrowAsync<McpException>`).

**Error mapping** (instead of HTTP status codes): `McpException` is thrown — not-found cases get `"... '{id}' was not found."`, `ArgumentException` maps to `"Validation failed: {message}"`, and `InvalidOperationException` passes its message through unchanged (conflict / ACME-not-configured).

**Advanced fields:** `routes[].transforms`, `cluster.healthCheck` and `cluster.httpRequest` are in the request/response DTOs (REST and MCP). On **update**, leaving one out (null) keeps the stored value; `[]` (transforms) or `{}` (the other two) clears it. Routes are paired with the stored ones by `routeId`, then hosts + path, then position when the route count is unchanged (`ApplicationDtoMapper.ToDomain(request, existing)`).

**Connecting a client:** `claude mcp add --transport http homeyarp http://localhost:5269/mcp` (Claude Code), or an `mcp.json`-style entry with `"type": "http", "url": "http://localhost:5269/mcp"`. Claude Desktop needs a custom connector or an `mcp-remote` bridge — it doesn't take remote HTTP URLs in `claude_desktop_config.json` directly. See the README's "MCP server" section for copy-paste snippets. Like the rest of the management surface, `/mcp` is unauthenticated — the management port must stay LAN-only.

## Validation rules

`ApplicationService.Validate` is invoked on Create and Update:

- `Name` is required (non-empty after trim) and must be unique across applications (case-insensitive).
- `Cluster.Destinations` must have at least one entry.
- Each destination requires a non-empty `Name` and an absolute URI for `Address` (`Uri.TryCreate(_, Absolute, out _)`).
- TLS rules (`ValidateTls`):
  - `Tls.Source != Manual` requires `Tls.Mode == Offload` — auto-managed sources only make sense when the proxy terminates TLS.
  - `Tls.Source == Manual && Tls.Mode == Offload` requires a non-null `CertificateId` (was previously silently dropped — now an explicit 400).
  - `Tls.Source != Manual` requires at least one non-empty hostname collected from `Routes[*].Hosts`.
  - `Tls.Source == External` rejects wildcard hostnames (HTTP-01 limitation).

`Update` additionally allows the current row to keep its own name (it only fails uniqueness if a *different* row owns the name).

## Change-token reload chain

The hot-reload story is built entirely on `Microsoft.Extensions.Primitives.ChangeToken`:

1. `JsonApplicationRepository` and `JsonCertificateRepository` each hold a `CancellationTokenSource`. Mutations no longer auto-fire — `IRuntimeReloadService` (and the renewal workers) call `SignalReload()` explicitly, which swaps in a fresh CTS via `Interlocked.Exchange` and `Cancel()`s the old one. `GetReloadToken()` returns a `CancellationChangeToken` wrapping the current CTS.
2. `HomeYarpConfigProvider` subscribes to the app repo's reload token via `ChangeToken.OnChange(repo.GetReloadToken, Rebuild)`. Each rebuild produces a new `IProxyConfig` snapshot; YARP picks it up and switches over without dropping in-flight requests.
3. `SniCertificateSelector` subscribes to *both* repos' reload tokens (apps decide which hostnames need a cert; certs may be uploaded/deleted). Its `Reload` re-projects the host→`X509Certificate2` map. Loaded `X509Certificate2` instances are **cached across reloads by `(certId, thumbprint)`** — if the manifest's `Thumbprint` matches the cached entry, the disk read + PEM→PFX roundtrip is skipped. When a cert is replaced (thumbprint changed) or orphaned (no app references it anymore), the prior `X509Certificate2` is **deferred-disposed 60 seconds later** so Schannel can finish in-flight handshakes against it (immediate disposal causes "Cannot find the requested object" errors on the very next handshake). Disposal scheduling uses the injected `TimeProvider` so tests can advance virtual time. The selector's `Dispose()` cancels all pending deferred disposals and disposes everything immediately. **`Select(sni)` is lock-free**: `_byHost` is a `volatile Dictionary<string, X509Certificate2>` that reload writers atomically replace; readers do one volatile load and a `TryGetValue` per TLS handshake (no lock, no allocation). The dict is treated as immutable post-publication, so concurrent readers and a publishing writer never race on contents.
4. `PassthroughRouteTable` (singleton, `HomeYarp.Application/Tls/`) subscribes to the app repo's reload token and maintains an `ImmutableDictionary<host, Application>` (+ wildcard suffix list) for O(1) `TryResolve(sni, out app)`. `TlsPassthroughConnectionHandler` consumes this instead of doing a per-connection `GetAllAsync` + nested LINQ scan.

### Snapshot-backed repositories

Both repos hold a `volatile ApplicationSnapshot` / `CertificateSnapshot` (immutable record holding `ImmutableArray<T> All` + `ImmutableDictionary<Guid, T> ById` + case-insensitive `ImmutableDictionary<string, T> ByName`). Reads are lock-free: `GetSnapshot()` is one volatile read, `GetByIdAsync`/`GetByNameAsync` wrap the snapshot's dictionary lookup in `Task.FromResult`, `GetAllAsync` returns the snapshot's `All` array. Writers acquire `_writeGate` (a `SemaphoreSlim`) only to serialize file I/O; once the file is on disk they rebuild the snapshot from the post-mutation `All` (via `ApplicationSnapshot.FromItems`) and `volatile`-store it. Because the rebuild reads from `newAll` rather than diffing against the prior snapshot, callers can mutate-in-place (Blazor JSON-edit path does this) and the `ByName` index stays correct after a rename. Initial load happens **synchronously in the constructor** — small-N JSON deserialize, fine at homelab scale, and removes a class of "consumer started before first read" races. Hot consumers (`HomeYarpConfigProvider.BuildConfig`, `SniCertificateSelector.ReloadCore`, `PassthroughRouteTable.RebuildCore`) call `GetSnapshot()` directly instead of going `.GetAwaiter().GetResult()` over the async API.

## DI lifetimes

| Service | Lifetime | Why |
|---|---|---|
| `IApplicationRepository`, `ICertificateRepository` | Singleton | Shared in-memory cache and change tokens. |
| `IProxyConfigProvider` (`HomeYarpConfigProvider`) | Singleton | Required by YARP. |
| `SniCertificateSelector`, `TlsPassthroughConnectionHandler` | Singleton | Plugged into Kestrel callbacks; cert cache is shared. |
| `IAcmeChallengeStore`, `IAcmeAccountStore` | Singleton | Challenge store is a process-wide token map; account store wraps shared on-disk state. |
| `AcmeRenewalService` | Hosted (Singleton) | Background loop. |
| `SelfSignedRenewalService` | Hosted (Singleton) | Background loop that auto-rotates self-signed certs within `RenewBefore` of expiry. |
| `RootCaService` / `RootCaInitializer` | Singleton / Hosted | Owns the instance root CA (load-or-create at startup) and signs `Internal` leaves. See the "Root CA" section. |
| `IApplicationService`, `ICertificateService`, `IAcmeService`, `ISelfSignedCertificateService`, `HomeYarpDbContext` | Scoped | Cheap, stateless; created per request/component activation. `AcmeService` and `SelfSignedCertificateService` each hold a static `ConcurrentDictionary<Guid, SemaphoreSlim>` to serialize concurrent issue/renew/regenerate calls for the same cert id. |

## Let's Encrypt / ACME

HomeYarp can issue and renew certificates from Let's Encrypt over the ACME HTTP-01 challenge — `HomeYarp.Application/Acme/`:

- **`AcmeService`** (scoped) drives both `IssueAsync` and `RenewAsync`. It loads or registers an account via `IAcmeAccountStore`, places an order with Certes, publishes each `KeyAuthz` to the `IAcmeChallengeStore`, calls `Validate()`, polls until the challenge resource turns valid, generates the cert with a fresh ES256 key, downloads the PEM chain, parses metadata exactly the way `CertificateService.UploadAsync` does, and persists via `ICertificateRepository.SaveAsync`. A `static ConcurrentDictionary<Guid, SemaphoreSlim>` serializes concurrent renewals for the same cert id.
- **`AcmeRenewalService` : `BackgroundService`** waits `Acme:StartupDelay` (60s default) then loops every `Acme:RenewalInterval` (24h default). Each tick it lists certs, filters those with `Acme is not null && NotAfter - now < RenewBefore`, and calls `RenewAsync` per cert. Failures log and continue — the next tick retries. The loop exits immediately if `Acme:Enabled == false`, so flipping the flag requires a restart.
- **`InMemoryAcmeChallengeStore`** is a singleton `ConcurrentDictionary<token, keyAuthz>`. `Program.cs` maps `GET /.well-known/acme-challenge/{token}` immediately before `MapReverseProxy()` so the literal endpoint wins over YARP's catch-all routing.
- **`FileAcmeAccountStore`** (in `HomeYarp.Persistance.Json`) persists the ACME account key + registration metadata at `{DataRoot}/acme/account.{sha8(directoryUrl)}.{pem|json}`. Account is scoped per directory URL, so flipping between staging and production creates separate accounts.
- **`Certificate.Acme`** is the marker. Manually-uploaded certs leave it null (renewal worker skips them); ACME-issued/renewed certs hold `{ Hostnames, AccountEmail, DirectoryUrl, KeyType, IssuedAt, RenewedAt? }`.

Configuration lives under `HomeYarp:Acme` in `appsettings.json`:

| Key | Default | Notes |
|---|---|---|
| `Enabled` | `false` | Master switch. Renewal worker exits immediately when false. |
| `AccountEmail` | `""` | Required when issuing. |
| `AgreeToTermsOfService` | `false` | Required when issuing. |
| `DirectoryUrl` | LE production | Set to `https://acme-staging-v02.api.letsencrypt.org/directory` for testing. |
| `KeyType` | `Ec256` | Or `Rsa2048`. |
| `RenewBefore` | `30.00:00:00` | Renew when `NotAfter - now` is below this. |
| `RenewalInterval` | `24:00:00` | How often the background worker checks. |
| `StartupDelay` | `00:01:00` | Grace period before the first tick. |

HTTP-01 requires inbound port 80 to reach the `Http` listener, so port-forward 80 → HomeYarp's Http port. Wildcards (`*.example.com`) are not supported — they require DNS-01.

REST surface: `POST /api/certificates/acme` issues, `POST /api/certificates/{id}/renew` renews. Blazor surface: `/certificates/request` (issuance form), `/certificates` shows ACME badge + per-row "Renew now" button, `/settings` shows a read-only ACME section.

`AcmeOptionsValidator` (in `Acme/`) exposes `EnsureConfigured(options)` (throws) + `IsConfigured(options)` (bool). `AcmeService` uses the former at issue/renew time; `ApplicationService` uses it before kicking off `Source = External` provisioning so the user gets a fast failure at app-save time. The Razor `ApplicationEdit.razor` page uses `IsConfigured` to gray out the External radio button when ACME isn't configured.

## Root CA (private certificate authority for `Internal` certs)

`HomeYarp.Application/RootCa/` — every instance generates **its own** root CA at first startup (`RootCaInitializer`
hosted service → `IRootCaService.EnsureInitializedAsync`), persisted by `FileRootCaStore` as
`{DataRoot}/ca/root.cert.pem` + `root.key.pem` (key file `0600`, dir `0700` on Unix). `SelfSignedCertificateService` now
signs every `Internal` leaf with it (random 16-byte serial, Authority Key Identifier, clamped to the CA's expiry) instead of
self-signing. Clients install the **root once** and trust all current and future Internal certs, including after renewals.

- CA parameters: ECDSA P-256, `CN=HomeYarp Local Root CA` (`HomeYarp:RootCa:CommonName`), 5475 days (`ValidityDays`),
  BasicConstraints `CA:true, pathLen:0` (critical), KeyUsage `KeyCertSign|CrlSign` (critical). Single tier: the server sends
  only the leaf; clients that trust the root validate the one-hop chain.
- Public surface (management port only): `GET /api/ca` (JSON: subject, thumbprint, SHA-256 fingerprint, validity, PEM),
  `GET /api/ca/root` (download `homeyarp-root-ca.crt`), MCP tool `get_root_ca`, and a **Root CA** button + install
  instructions dialog (`TrustRootCaDialog`) on `/certificates`. Never serves the key.
- **Guided install page `/trust`** (nav: "Install CA"; `Components/Pages/InstallRootCa.razor`): auto-detects the device (JS `navigator.userAgent`) and
  shows Windows / Chromebook / Linux+macOS / Android steps with copy-to-clipboard one-liners, plus a **Check this device** button that
  probes every Internal hostname from the browser (`fetch(..., {mode:"no-cors"})` resolves only if the TLS handshake validates).
  Installers are generated by `WebServer/RootCa/RootCaInstallScripts.cs` and served at `GET /api/ca/install/{windows.ps1,windows.cmd,linux.sh}` —
  each embeds the PUBLIC cert and refuses to install unless its SHA-256 equals the fingerprint shown in the UI (`DRY_RUN=1` previews the
  shell script). Host strings put into a script are validated by `SafeBaseUrl` (no Host-header injection). The page is plain HTTP on the
  management port, so `navigator.clipboard` is unavailable — `trust.js` uses `execCommand("copy")`. ChromeOS has no scriptable path
  (Settings → Certificates → Authorities → Import).
- **Legacy migration is opt-in:** `HomeYarp:RootCa:MigrateLegacyCertificates` (default `false`). When `true`, the
  self-signed renewal worker re-issues every `Internal` cert whose issuer is not the root CA's subject (the old per-cert
  self-signed ones) on its next tick and reloads. Turn it on only **after** the root is installed on every client that pinned
  an individual leaf (CI runners' OS store + `/etc/docker/certs.d`, Node `NODE_EXTRA_CA_CERTS` bundles, workstation stores) —
  re-signing makes a pinned leaf stop validating. Regenerating a cert always signs under the current root regardless of the flag.
- **The CA private key is the most sensitive file HomeYarp owns** — anyone holding it can mint a trusted cert for any
  hostname on every device that trusts the root (far worse than leaking one app's leaf key). Keep `{DataRoot}/ca/` out of
  git, container images and shared backups; back it up with the rest of the data folder only to storage you control. Losing
  it is an inconvenience, not an incident: a fresh CA is generated on next start (logged as a warning) and every device must
  re-import the new root; with the flag on, all Internal certs are re-signed automatically.
- Design notes: Reports `homeyarp-native-root-ca-design` (Option C). Manual and ACME (`External`) certs are unaffected.

## Self-signed certificates

HomeYarp can generate self-signed certificates itself for internal-only services — `HomeYarp.Application/SelfSigned/`:

- **`SelfSignedCertificateService`** (scoped) drives `IssueAsync(name, friendlyName, hostnames, keyType, validityDays)` and two `RegenerateAsync` overloads — one no-arg (used by the cert page's "Regenerate" button and the renewal worker) and one taking new hostnames (used by `ApplicationService` when route hosts change on an `Internal`-source app). Both eventually go through `RegenerateInternalAsync`. Generation uses BCL `CertificateRequest`: build a `SubjectAlternativeNameBuilder` adding entries as DNS names by default, IP addresses when `IPAddress.TryParse` succeeds; configure key (`ECDsa.Create(NistP256)` or `RSA.Create(2048)`); set `BasicConstraints(false)`, `KeyUsage(DigitalSignature | KeyEncipherment, critical)`, `EnhancedKeyUsage(serverAuth)`, `SubjectKeyIdentifier`; call `CreateSelfSigned(notBefore, notAfter)`; export cert via `ExportCertificatePem()` and key via `ExportPkcs8PrivateKeyPem()`. The PEM material has the same shape as ACME or upload — `SniCertificateSelector.LoadX509` handles it identically.
- **`Certificate.SelfSigned`** is the marker for HomeYarp-generated certs. `{ Hostnames, KeyType, ValidityDays, IssuedAt, RegeneratedAt? }`. Mutually exclusive with `Certificate.Acme`.
- **`SelfSignedRenewalService` : `BackgroundService`** waits `SelfSigned:StartupDelay` (60s default) then loops every `SelfSigned:RenewalInterval` (24h default). Each tick it lists certs, filters those with `SelfSigned is not null && NotAfter - now < RenewBefore`, and calls `RegenerateAsync(cert.Id, ct)` per cert — same id, fresh key, fresh expiry, hostnames carried over. Failures log and continue — the next tick retries. The loop exits immediately if `SelfSigned:Enabled == false`, so flipping the flag requires a restart. Manual regeneration via UI button or `POST /api/certificates/{id}/regenerate` still works on demand. Wildcards and IP SANs are accepted (since we control issuance).

Configuration lives under `HomeYarp:SelfSigned` in `appsettings.json`:

| Key | Default | Notes |
|---|---|---|
| `Enabled` | `true` | Master switch. Default-on — self-signed renewal is purely local with no rate limits or external deps. Renewal worker exits immediately when false. |
| `RenewBefore` | `30.00:00:00` | Renew when `NotAfter - now` is below this. |
| `RenewalInterval` | `24:00:00` | How often the background worker checks. |
| `StartupDelay` | `00:01:00` | Grace period before the first tick. |

REST surface: `POST /api/certificates/self-signed` issues, `POST /api/certificates/{id}/regenerate` regenerates. Blazor surface: `/certificates/generate` (issuance form), `/certificates` shows "Self-signed" badge + per-row "Regenerate" button.

## Auto-managed certificate lifecycle (Internal / External sources)

`ApplicationService` owns the cert when `Tls.Source != Manual`. Logic lives in `EnsureAutoManagedCertificateAsync(incoming, previous)`, called from both `CreateAsync` and `UpdateAsync` *before* the app row is persisted:

- **Source switch** (Internal↔External, or auto→Manual): the previously auto-managed cert (1:1 with the app) is deleted. This is silent — there's no confirmation in the UI; the user explicitly changed sources.
- **Reuse-if-unchanged**: if `newSource == prevSource` and the existing cert's `Hostnames` (`SelfSigned.Hostnames` or `Acme.Hostnames`) match the route hosts, leave it alone.
- **Hostname change on `Internal`**: regenerate via `ISelfSignedCertificateService.RegenerateAsync(id, newHostnames)`. Same cert id, fresh key, fresh expiry, updated SANs.
- **Hostname change on `External`**: throws `InvalidOperationException` ("Delete and recreate, or switch to Manual"). v1 doesn't support ACME re-issue with new hostnames — it'd require a fresh order across the network and a new account-key signature; the cleanest follow-up is `IAcmeService.ReissueAsync(id, hostnames)`.
- **First-time `Internal` provisioning**: issue via `ISelfSignedCertificateService.IssueAsync` with `keyType = Ec256`, `validityDays = 365`, name = `{appName}-internal`, friendly name = `{displayName ?? appName} (internal)`.
- **First-time `External` provisioning**: `AcmeOptionsValidator.EnsureConfigured` first, then `IAcmeService.IssueAsync`, name = `{appName}-external`, friendly name = `{displayName ?? appName} (Let's Encrypt)`.
- **App delete**: `DeleteAsync` reads the app first; if `Tls.Source != Manual && CertificateId is { }`, the cert is deleted immediately after the app row.

The auto-managed cert's `Name` is stable at creation — renaming the app doesn't rename the cert. Linkage is by `Tls.CertificateId`, so nothing breaks; the cert just keeps its original `{oldName}-{source}` slug.

`ApplicationService` therefore depends on `IApplicationRepository`, `ICertificateRepository` (for direct delete), `ISelfSignedCertificateService`, `IAcmeService`, and `IOptionsMonitor<AcmeOptions>`. All scoped, all in the same project except the options monitor.

## Application edit: Simple vs Advanced view

`ApplicationEdit.razor` exposes two views, toggled by a control at the top:

- **Simple** (default) — the existing form: Identity, Routes (Hosts/Path/Order, multiple), TLS (Mode/Source/Certificate), Cluster (LoadBalancingPolicy + multiple Destinations).
- **Advanced (JSON)** — a Monaco editor (BlazorMonaco, `vs-dark`) bound to the full `HomeYarp.Domain.Application` JSON. Use this to set advanced fields the simple form doesn't expose: `routes[].transforms`, `cluster.healthCheck.active`, `cluster.healthCheck.passive`, `cluster.httpRequest`.

State machine:
- `Simple → Advanced`: serializes `_model` (web-defaults JSON, indented, `JsonStringEnumConverter`) into the editor buffer.
- `Advanced → Simple`: parses the buffer back into `Application`. If the JSON is malformed, the toggle is blocked and an error message is shown — fix the JSON or stay in Advanced.
- Save in either mode goes through `IApplicationService.{Create,Update}Async` so all validation rules still apply (name uniqueness, TLS rules, ACME gating, auto-managed cert lifecycle).

**REST/MCP updates and the Advanced fields:** see "Advanced fields" in the MCP section: omitted = kept, `[]`/`{}` = cleared. The JSON editor bypasses the DTOs and always replaces the whole application. **Hand-edited files:** `JsonApplicationRepository` reads `{DataRoot}/applications/*.json` only at startup; `POST /api/runtime/reload` applies the in-memory store, so a manual file edit needs a container restart (and a later API write overwrites it).

## Listeners

Configured under `HomeYarp:Listeners` in `appsettings.json`. Each port is optional — set to `null` or `0` to disable. Defaults in dev:

- `Http: 5268` — plain HTTP. Hosts HTTP-mode proxy routes and the ACME HTTP-01 challenge endpoint.
- `HttpsOffload: 5443` — Kestrel HTTPS endpoint. `SniCertificateSelector` picks a cert by SNI. Decrypted requests flow through YARP to the backend (typically as plain HTTP). Apps with `Tls.Mode == Offload` and a `CertificateId` are reachable here.
- `HttpsPassthrough: 5444` — raw TCP listener with `TlsPassthroughConnectionHandler`. The handler peeks the ClientHello, parses SNI, finds the matching app whose `Tls.Mode == Passthrough`, opens a TCP socket to the backend (host:port from the first destination's address), replays the buffered bytes, then bidirectionally pumps data. The proxy never decrypts — the backend terminates TLS itself.
- `Management: 5269` — plain HTTP listener for the management surface (Blazor UI, REST API, MCP). When set, the management endpoints only route on connections that arrived on this port. **The gate is `LocalPortMatcherPolicy` (`HomeYarp.WebServer/LocalPortRestriction.cs`), a routing `MatcherPolicy` keyed on `HttpContext.Connection.LocalPort`** — a connection fact the client cannot spoof. Deliberately NOT `RequireHost("*:5269")`: `HostMatcherPolicy` matches the port in the *client-supplied Host header*, so a WAN client hitting the public port with `Host: x:5269` would sail through it (the docs warn about exactly this — "to prevent host and port spoofing, use `ConnectionInfo.LocalPort`"). Candidate-level invalidation (not a middleware 404) means YARP's catch-all still matches `/api/*` paths on the public listeners, so proxied apps that serve their own `/api/*` routes keep working. When `Management` is unset/0 the gate is off and management answers on every listener (pre-5269 behavior). `HomeYarp:Management:Hosts` remains as an optional additional Host allowlist; both gates AND together.

Production deployments would typically map these to 80/443/8443 (or whatever the user's port-forwarding scheme requires) and publish the management port **only to the LAN** — never in the WAN port-forward. That makes WAN unreachability of the management surface a network-layer fact rather than a header check.

## Logging

HomeYarp uses **Serilog** as the provider behind `Microsoft.Extensions.Logging.ILogger<T>` — call sites use the standard MEL API everywhere, Serilog is just the sink dispatcher. Wired in `HomeYarp.WebServer/Program.cs`:

1. **Two-stage bootstrap.** `Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger()` *before* `WebApplication.CreateBuilder` — captures any exception thrown while the host is still being built (Kestrel binding errors, malformed config, etc.). Then `builder.Host.UseSerilog((ctx, services, cfg) => cfg.ReadFrom.Configuration(ctx.Configuration).ReadFrom.Services(services).Enrich.FromLogContext().Enrich.WithProperty("Application", "HomeYarp"))` swaps in the real logger. The whole `app.Run()` is wrapped in `try/catch/finally` with `Log.CloseAndFlush()`.
2. **`UseSerilogRequestLogging`** emits one structured line per HTTP request (method, path, status, elapsed). The `GetLevel` callback demotes `/_blazor/*`, `/_framework/*`, `/_content/*` to Debug so the Blazor server-side render heartbeat doesn't drown the console.
3. **Default sink: Console.** Declared in `appsettings.json` `Serilog:WriteTo`. `appsettings.Development.json` overrides `MinimumLevel:Override:HomeYarp` → `Debug` so the YARP rebuild + SNI binding traces are visible during dev.
4. **Optional sinks: File and Seq.** Both NuGet packages (`Serilog.Sinks.File`, `Serilog.Sinks.Seq`) are referenced by `HomeYarp.WebServer.csproj` but **silent unless the user adds them to `Serilog:WriteTo`**. README has copy-paste-ready snippets. Adding any other Serilog ecosystem sink is `<PackageReference />` + entry in `Serilog:Using` + `Serilog:WriteTo` — no code changes needed thanks to `ReadFrom.Configuration`.

**Convention: routing-related logs carry `{AppId}` and `{AppName}`.** This applies everywhere the app's identity is in scope — `HomeYarpConfigProvider.BuildConfig` (per-app `BeginScope`), `SniCertificateSelector.Reload` (per-app `BeginScope`), `TlsPassthroughConnectionHandler.OnConnectedAsync` (direct templates after the SNI→app resolve), and every `ApplicationService` write path (Create/Update/Delete + the `EnsureAutoManagedCertificateAsync` decision branches). When adding new routing-adjacent code, keep the convention so users can filter by `AppId = '...'` in Seq / by grep on the console.

Services that gained an `ILogger<T>` constructor parameter use the **nullable-logger pattern** (`ILogger<T>? logger = null` → fallback to `NullLogger<T>.Instance`) so existing tests don't have to plumb a logger through; controllers take a non-nullable one (DI guarantees it). Tests pass `NullLogger<T>.Instance` for the controllers (see `WebServer/Controllers/*ControllerTests.cs`).

## Key design decisions

- **`Application.Name` is the user-facing slug** (unique) and surfaces in YARP IDs as `{Name}-cluster` / `{Name}-route-{i}`. `Application.Id` (Guid) is the stable identity used by the management API.
- **One JSON file per Application** — atomic writes, easy to diff/hand-edit.
- **`IApplicationRepository` is registered as a singleton** because YARP requires the `IProxyConfigProvider` to be a singleton, and the provider needs the repo's in-memory cache + change-token to drive hot reload.
- **DTOs live in WebServer**, not Domain. The controller maps in/out at the API boundary; Blazor pages bind to domain types directly since they're in-process.
- **Blazor Server (interactive) over WASM** for simplicity — single project, no separate hosting story, direct access to `IApplicationService`. Antiforgery is enabled (`UseAntiforgery()`) as required by interactive components.
- **TLS offload and passthrough live on separate ports**, not unified on :443. Kestrel's HTTPS pipeline can't coexist with a raw-TCP `ConnectionHandler` on the same listener, so we expose two endpoints. Each app's `Tls.Mode` determines which port it's reachable on.
- **PEM, not PFX, for cert uploads.** Stored as `{id}.cert.pem` + `{id}.key.pem` next to a JSON manifest holding parsed metadata (subject, issuer, SANs, expiry, thumbprint). The selector roundtrips PEM → in-memory PFX before handing the cert to Kestrel — `X509Certificate2.CreateFromPem` alone produces a cert whose private key Schannel can't see during the handshake.
- **Private keys are stored unencrypted on disk for v1.** Acceptable for a homelab; encrypting at rest (DPAPI / Data Protection) is a known follow-up.
- **All code in `HomeYarp.{Domain,Application,Persistance,WebServer}` ships with unit-test coverage.** New features and bug fixes ship with tests in the *same* PR — see the Testing section below for stack and conventions.
- **`AuthorizationPolicy` on `Application` is a string placeholder** — not yet wired to ASP.NET Core auth. Adding policy registration + binding to YARP routes is the next iteration.
- **Three certificate sources, one shape on disk.** Manual upload, self-signed, and ACME all produce the same `Certificate` record + `{cert,key}.pem` pair. The `SelfSigned` and `Acme` metadata blocks are mutually exclusive — at most one set; both null means manual upload. The selector and proxy don't care which source produced a cert.
- **Auto-managed certs are 1:1 with their owning application.** Naming convention `{appName}-{internal|external}` makes them discoverable; ownership is enforced by `ApplicationService` cleaning up on source switch + app delete.
- **Tests live in `HomeYarp.Tests` and run via `dotnet test --solution HomeYarp.WebServer.slnx`.** See the Testing section below.

## Naming gotcha

`HomeYarp.Domain.Application` (the domain aggregate) collides with `HomeYarp.Application` (the project namespace) and with `Microsoft.AspNetCore.Builder.WebApplication` in the WebServer host. Razor components and DI registrations almost always need the fully-qualified `HomeYarp.Domain.Application` to disambiguate — see `Components/Pages/Applications.razor` and `ApplicationEdit.razor` for the pattern. New code in `HomeYarp.Application` can use the unqualified `Application` since the namespace `using HomeYarp.Domain;` makes it accessible.

## Testing

`HomeYarp.Tests` (net10.0) covers all four source projects. Tests mirror the source folder layout — to find or add a test for `HomeYarp.Application/Services/ApplicationService.cs`, look in `HomeYarp.Tests/Application/Services/`.

**Stack:** xUnit v3 on Microsoft.Testing.Platform · NSubstitute (mocks) · Shouldly (assertions) · `Microsoft.Extensions.TimeProvider.Testing` (FakeTimeProvider) for time-dependent code.

**Run:**
```bash
dotnet test --solution HomeYarp.WebServer.slnx
```
(`dotnet test HomeYarp.WebServer.slnx` is rejected by the SDK; pass `--solution` explicitly.)

**Conventions:**
- Test names read as a sentence: `Method_Scenario_Expectation`, e.g. `CreateAsync_WhenNameAlreadyExists_ThrowsInvalidOperationException`.
- Mock the abstractions (`IApplicationRepository`, `ICertificateRepository`, `ISelfSignedCertificateService`, `IAcmeService`, `IAcmeAccountStore`, `IAcmeChallengeStore`, etc.) via NSubstitute.
- Use real concrete types where the implementation is simple and side-effect-free (`AcmeOptionsValidator`, `InMemoryAcmeChallengeStore`, JSON repos against a `TempDirectory`).
- Inject `FakeTimeProvider` wherever the SUT takes a `TimeProvider` (`SelfSignedCertificateService`, `AcmeService`, `AcmeRenewalService`).
- Assertions: prefer Shouldly (`.ShouldBe`, `.ShouldThrow<T>`, `.ShouldNotBeNull`, `.ShouldContain`) over xUnit's `Assert.*`.
- The `HomeYarp.Domain.Application` ↔ `HomeYarp.Application` namespace collision is avoided in tests by the global alias `DomainApplication = HomeYarp.Domain.Application` in `HomeYarp.Tests/GlobalUsings.cs`. Use `DomainApplication` or fully-qualify; bare `Application` will fail with CS0118.
- `HomeYarp.Application.csproj` declares `<InternalsVisibleTo Include="HomeYarp.Tests" />` so internal types like `TlsClientHelloParser` can be tested directly.

**The "tests-with-features" rule:** anything you add to `HomeYarp.{Domain,Application,Persistance,WebServer}/` ships with corresponding tests in `HomeYarp.Tests/` in the same PR. Bug fixes ship with a regression test that fails before and passes after the fix.

**Out of scope for unit tests** (need integration tests, tracked separately):
- Live ACME orchestration in `AcmeService.OrchestrateOrderAsync` — Certes drives real Let's Encrypt traffic. Unit tests cover the gating paths only (input validation, name uniqueness, "renew on a non-ACME cert", `EnsureConfigured` wiring).
- `TlsPassthroughConnectionHandler.OnConnectedAsync` end-to-end TCP pumping. The static `HostMatches` and `ParseTcpTarget` helpers are private — they would need promotion to internal to be unit-testable.
- Full Kestrel-in-process tests (`WebApplicationFactory`) of the proxy pipeline.
- MCP protocol round-trips (initialize / tools-list / tools-call over Streamable HTTP against `/mcp`). Unit tests cover the tool classes directly; the protocol layer is the SDK's responsibility.

## Local data

Applications are written to `HomeYarp.WebServer/bin/Debug/net{TFM}/data/applications/` when running via `dotnet run` (relative to `AppContext.BaseDirectory`). The path is configurable via the `HomeYarp:Storage:DataRoot` setting; absolute paths are honored as-is. The `data/` folder is gitignored.
