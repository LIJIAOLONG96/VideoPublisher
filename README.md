# VideoPublisher

Small, self-hosted **.NET 10 Native AOT** API for TikTok Login Kit and **Direct Post (`video.publish`)**. Linux x64 ZIP distribution; no .NET runtime installation, database, MagicBox login, or MagicBox server required. This repository is a backend bridge for your publishing tool, not a desktop editor or a standalone video-selection UI.

Every caller supplies its own TikTok app credentials and tokens through HTTPS request bodies. The deployment has a separate service access key; it does not have a global TikTok Client Secret.

## Important TikTok restrictions

- Register Login Kit and Content Posting API in each user's TikTok developer application. Obtain `user.info.basic` and `video.publish` approval. This service does not bypass permission approval, app audit, account restrictions, posting limits, or moderation.
- Unaudited clients are restricted to private publishing. Do not promise public one-click posting merely because the HTTP implementation works. TikTok also reviews the purpose and UX of publishing products; a personal/internal uploader is not automatically eligible for public Direct Post approval. Each self-hosted app still has to meet TikTok's requirements.
- The calling tool must show the current creator identity, video preview, editable caption, actual privacy choices (without a preselected privacy default), interaction controls, commercial-content disclosures, AI-content labeling where applicable, and relevant consent declarations. It must obtain explicit consent for the exact video and settings before sending `user_confirmed: true`. That boolean is a caller assertion, not independent proof of compliance.
- Promoting the creator's own business uses `brand_organic_toggle`; paid third-party partnerships use `brand_content_toggle`. Accurately disclose commercial or AI-generated content. Do not use default false values to hide required disclosures.
- This implementation uses `/v2/post/publish/video/init/`, **not** `/inbox/video/init/`. There is no `video.upload` draft flow.

Official references: [Direct Post](https://developers.tiktok.com/docs/en/content-posting-api-reference-direct-post), [creator info](https://developers.tiktok.com/docs/en/content-posting-api-reference-query-creator-info), [media transfer](https://developers.tiktok.com/docs/en/content-posting-api-media-transfer-guide), [post status](https://developers.tiktok.com/docs/en/content-posting-api-reference-get-video-status), [sharing guidelines](https://developers.tiktok.com/docs/en/content-sharing-guidelines), [access tokens](https://developers.tiktok.com/docs/en/oauth-user-access-token-management).

## Get a Linux ZIP without a Linux computer

1. Commit and push this repository to GitHub. No TikTok keys or service secrets belong in Git.
2. Open **Actions -> Linux Native AOT ZIP -> Run workflow** on the default branch. The workflow is manual only; it does not create releases or deploy anything.
3. After success, download the **VideoPublisher-linux-x64** artifact. GitHub's artifact download is an outer ZIP containing the actual `VideoPublisher-linux-x64.zip` and its `.sha256` file. Distribute that inner application ZIP and checksum.

GitHub provides the Linux machine, .NET 10 SDK, clang, and native dependencies. The job runs the offline checks, compiles Native AOT, starts the actual native executable with offline dummy credentials, checks selected endpoints, and verifies the ZIP. Logs report executable and compressed byte sizes. No real TikTok authorization or posting occurs. Hosted runner availability and charges depend on your GitHub plan.

The ZIP is self-contained with respect to .NET, **not a fully static executable**: it targets x64 glibc Linux built on Ubuntu 22.04 (glibc 2.35 baseline). Ubuntu 22.04/24.04 x64 are the intended deployment systems. OS libraries such as glibc and OpenSSL 3, CA certificates, and outbound HTTPS access to TikTok are still needed. ARM64, Alpine/musl, and older glibc systems need different builds. Native smoke tests on the build runner are not a guarantee for every distribution. Actual size must be measured, not assumed to be a few MB.

## Linux deployment

Use a public HTTPS domain with a valid certificate. Register this exact address in TikTok Login Kit:

```text
https://publisher.example.com/oauth/tiktok/callback
```

Replace the example domain everywhere. The callback address is the only public service address configured by the deployment, preventing callers from using this instance to exchange codes for another callback. It is not a TikTok app credential.

Unzip into `/opt/video-publisher`, preserving the directory layout, then:

```bash
sha256sum -c VideoPublisher-linux-x64.zip.sha256
chmod +x /opt/video-publisher/VideoPublisher
openssl rand -hex 32
```

Run the checksum command where the downloaded ZIP and `.sha256` are located. The last command generates a private service key; put it in `Publisher__ApiKey`, never in Git, a URL, or a public browser bundle.

Copy `deploy/video-publisher.env.example` to `/etc/video-publisher.env`, fill in the service key and real callback address, and restrict it to the service administrator (`chmod 600`). The default key is empty so an unconfigured process refuses to start. For a foreground test, under an account allowed to read that file:

```bash
set -a
. /etc/video-publisher.env
set +a
cd /opt/video-publisher
./VideoPublisher
```

Only bind the service to loopback behind a reverse proxy. `deploy/nginx.conf.example` provides HTTPS and suppresses request URL logging because OAuth callback URLs contain authorization codes and state. Install your own certificate and adjust the example domain and paths. Also disable or redact full-URL/query, header, and body capture in load balancers, panels, CDNs, APM and error logging. The sample disables Nginx error logging to avoid query leakage; arrange appropriately redacted diagnostics if required.

For systemd, create an unprivileged `video-publisher` account/group, make `/opt/video-publisher` readable/executable to it, and install `deploy/video-publisher.service`. The unit reads `/etc/video-publisher.env` and provides restart and filesystem hardening. Review and apply OS/service changes as the deployment administrator; no installer silently changes users, services, certificates, or firewall settings. Verify with `curl http://127.0.0.1:8080/health`.

The only public endpoints are `GET /health` and `GET /oauth/tiktok/callback`. All other endpoints, including `/openapi/v1.json`, require:

```http
Authorization: Bearer YOUR_DEPLOYMENT_SERVICE_KEY
Content-Type: application/json
```

The API uses `snake_case` and rejects duplicate or unknown input fields. Errors use `application/problem+json` with a safe `title`, `status`, `detail`, and `trace_id`. The service does not enable CORS, cookies, or browser credential storage. Distribute the service key only to trusted native tools; it is an instance-wide access key, not tenant isolation. JSON request bodies are limited to 64 KiB; the server does not accept video bodies.

## Calling-tool integration

Examples for every endpoint are in `VideoPublisher.http`. The publishing example intentionally starts with `user_confirmed: false` to prevent accidental posting. Set secrets in process environment variables used by your HTTP client, not committed files. The protected OpenAPI document is at `/openapi/v1.json`.

### 1. Authorize

`POST /api/tiktok/authorizations`:

```json
{
  "client_key": "THE_USER_APP_KEY",
  "client_secret": "THE_USER_APP_SECRET",
  "redirect_uri": "https://publisher.example.com/oauth/tiktok/callback"
}
```

Save `authorization_id` and private `receipt_token` in the calling tool, then open `authorization_url` in the system browser. The URL requests only `user.info.basic,video.publish`, without Client Secret. Complete TikTok login and consent. The server callback exchanges the code and displays only a return-to-tool message, never tokens.

While waiting, call `POST /api/tiktok/authorizations/result` with:

```json
{
  "authorization_id": "FROM_CREATE_RESPONSE",
  "receipt_token": "FROM_CREATE_RESPONSE"
}
```

Poll at most once every 3 seconds. HTTP 202 means pending. HTTP 200 contains `status: completed` plus `tokens`, or `status: failed` plus a safe error code. A completed/failed receipt is consumed **once**; HTTP 410 means expired, invalid, or consumed. If the completed response is lost, authorize again rather than replaying an old code. The receipt and callback expire 10 minutes after creation; expired memory entries are pruned on access and every minute. Browser callback failures can still be inspected through the private receipt.

Keep tokens securely in the calling tool's OS credential store. `POST /api/tiktok/tokens/refresh` accepts the user's `client_key`, `client_secret`, and `refresh_token`. Save any rotated refresh token atomically; do not blindly retry a refresh with an obsolete token. There is no central account/token database.

### 2. Query capabilities and obtain consent

Call `POST /api/tiktok/account` and `POST /api/tiktok/creator-info` with `{ "access_token": "..." }`. Present creator identity and current options in the tool. A later initialization rechecks the creator's privacy, interaction and duration capabilities; stale choices are rejected, not silently downgraded.

### 3. Initialize direct publication

`POST /api/tiktok/videos/init` accepts:

```json
{
  "request_id": "413b871c-05a6-44da-b7ee-3bb28cfe4c8f",
  "access_token": "THE_USER_ACCESS_TOKEN",
  "video_size": 78643217,
  "video_duration_seconds": 15,
  "user_confirmed": true,
  "post_info": {
    "title": "Product demonstration",
    "privacy_level": "SELF_ONLY",
    "disable_comment": true,
    "disable_duet": true,
    "disable_stitch": true,
    "brand_content_toggle": false,
    "brand_organic_toggle": true,
    "is_aigc": false
  }
}
```

This example applies only after the user actually chooses these settings and confirms. Measure the actual file's byte length and duration in the calling tool. Duration is supplied by the caller, not probed by the server; TikTok remains authoritative for codec, dimensions, duration, and policy checks.

Persist one new UUID `request_id` **before** the initialization. An identical request returns the same cached outcome for 24 hours within this running process; changed parameters using that ID return 409. Concurrent duplicates share one upstream call. Failures are cached too, preventing blind retries after an ambiguous upstream response. Do not generate a new ID just to evade an error. Service restarts lose this protection; save `publish_id` as soon as received and never automatically replay an ambiguous publish after restart. A durable, multi-tenant production platform needs persistent idempotency storage, which is deliberately not included in this small single-instance service.

A successful response contains `publish_id`, `upload_url`, `video_size`, `chunk_size`, and `total_chunk_count`. Initialization is **not** upload or publication success.

### 4. Upload video bytes directly from the calling tool

To keep the server small and bandwidth-independent, the desktop/native tool PUTs file bytes directly to TikTok's full signed `upload_url`. The URL expires after one hour. Never log/share the signed URL. Do not send the service key or TikTok access-token header to it. Do not use an HTTP client with redirects or inherited bearer headers. This repository supplies the initialization contract, not the existing promotion tool's upload UI/implementation.

For zero-based chunk index `i`:

```text
start  = i * chunk_size
length = (i == total_chunk_count - 1) ? video_size - start : chunk_size
end    = start + length - 1

PUT {complete upload_url}
Content-Type: video/mp4
Content-Length: {length}
Content-Range: bytes {start}-{end}/{video_size}

{exact file bytes from start through end}
```

Upload sequentially, not in parallel. For the 78,643,217-byte example the service returns 10,485,760-byte chunks with count 7; the final chunk is 15,728,657 bytes. The remainder is merged into the last chunk, **not** emitted as an extra small chunk. TikTok accepts 206 for intermediate chunks and 201 for the final chunk. Use `video/quicktime` for MOV or `video/webm` for WebM. MP4 is recommended. Maximum accepted file size here is a conservative 4,000,000,000 bytes.

On an interrupted upload, do not blindly initialize another publication or retry a PUT without knowing the uploaded offset. Query status and reconcile the offset. The API does not automatically retry commands with potential publishing side effects. Browser-only direct upload also depends on TikTok CORS support and is not promised; the intended caller is a desktop/native tool.

### 5. Query the actual outcome

`POST /api/tiktok/videos/status` with `access_token` and `publish_id`. Poll no faster than every 3 seconds and respect TikTok's rate limits. `PROCESSING_UPLOAD`/`PROCESSING_DOWNLOAD` are pending; `FAILED` is a real publishing failure even though the status-query HTTP request succeeded. Only `PUBLISH_COMPLETE` means posted, and that does not necessarily mean public: moderation/privacy may still prevent a public post ID. The upstream misspelling `publicaly_available_post_id` is preserved, with IDs returned as strings to prevent JavaScript integer precision loss.

## State and security boundaries

- No DB, file-based token vault, persistent pending callbacks, MagicBox dependencies, or platform-owned TikTok credentials.
- Client Secrets are retained only for an active authorization in process memory, cleared when the callback starts, and never embedded in URLs, responses or logs. Tokens awaiting collection expire with the authorization. Managed memory is not a hardware vault; trust the host administrator.
- Authorization state is 256-bit random, expires, and can be claimed once. Token receipt additionally requires an independent 256-bit secret and the service key. Different callers' receipts cannot be read with only the service key or state.
- Request logs suppress full hosting URLs and outbound HttpClient logging. Errors never echo upstream bodies or secret-bearing exception messages. Do not enable HTTP body logging or diagnostic dumps on a host holding real secrets.
- Upstream hosts and endpoints are fixed. HTTP redirects are disabled. The API has no arbitrary URL fetch, executable, local filesystem upload, remote credential check, or URL-to-video proxy.
- In-memory limits: 256 pending authorizations, 512 publish records, 120 requests/minute per direct peer IP, with no queue. Behind the example reverse proxy all clients share its peer limit; forwarded headers are intentionally not trusted. Add appropriately scoped proxy limits when needed.
- Use one process/replica. Restarts clear pending authorizations, uncollected tokens, and publish deduplication records. Upstream publishing can continue after your connection or server ends. Cancellation is not an upstream rollback. Refresh is explicit; no hidden refresh/publish retries occur.
- Non-success upstream HTTP/API responses map to 502 with a safe upstream code; network timeout maps to 504. Failed OAuth outcomes require a new authorization. The service key is deployer-controlled access, not a public hosted multi-user authentication system.

## Windows development and offline verification

Install the .NET 10 SDK. `global.json` selects .NET 10 even if a newer major SDK is installed.

```powershell
dotnet build .\src\VideoPublisher\VideoPublisher.csproj -c Release
dotnet run --project .\tests\VideoPublisher.Checks\VideoPublisher.Checks.csproj -c Release
```

The package-free check program starts its own loopback server on an allocated port and supplies fake TikTok HTTP responses. It validates real routes, source-generated JSON with reflection disabled, authorization receipts/replay/expiry, refresh, scope checks, creator constraints, publish deduplication, large numeric post IDs, OpenAPI references, safe errors and logs. It does not publish or use real secrets.

For a manually started development service, set `Publisher__ApiKey` and `Publisher__CallbackUri`, then run:

```powershell
dotnet run --project .\src\VideoPublisher\VideoPublisher.csproj -- --urls http://127.0.0.1:8080
```

Public TikTok callbacks require your configured HTTPS deployment; localhost development alone does not provide that. No automatic tunnel or certificate installation is included.

Native AOT cannot be cross-published from Windows to Linux with the normal .NET toolchain. On Linux x64 with clang, zlib development files, zip/unzip, curl and .NET 10 SDK installed, `bash scripts/package-linux.sh` runs the same build as CI. A static OpenAPI document avoids reflection-heavy documentation dependencies; an offline check guards route/reference drift. GitHub Actions and real TikTok account integration are not proven by a successful Windows JIT test run. Run the workflow and then validate the final binary on the deployment host before distribution.

Existing MagicBox TikTok code is intentionally not deleted or changed by this repository. Switch the promotion tool to the new API and verify the full flow before separately removing that old module. No commits, pushes, releases, cloud deployments, or real publications are performed by local verification.