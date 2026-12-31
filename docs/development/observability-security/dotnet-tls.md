# .NET TLS and network-access requirements

This document records the TLS and network-access guidance required by
[observability-security.md](../../spec/observability-security.md)'s "Require TLS-capable production connection
strings and document Atlas network-access requirements" for implementation-map
[slice 19](../../spec/implementation-map.md). This project does not implement its own TLS handling: every
provider/store takes an `IMongoDatabase` and delegates entirely to `MongoDB.Driver`'s own
connection and TLS negotiation. This document is therefore deployment guidance, not a description of new code.

## Why this project has no TLS-specific code

Every provider, store and index manager is created from an `IMongoDatabase`
([ADR 0024](../../decisions/0024-create-everything-from-a-database-and-own-nothing.md)), so the
application creates the `MongoClient` and owns connection-string parsing and TLS configuration. Nothing here adds, strips,
or overrides TLS-related options -- `MongoDB.Driver` alone is responsible for negotiating TLS, certificate validation, and
any client-certificate/mTLS configuration a connection string or `MongoClientSettings` requests.

## Production connection-string requirements

- Use `mongodb+srv://` (Atlas/DNS-seedlist) connection strings where available; these default to TLS enabled and
  do not require an explicit `tls=true` parameter.
- For non-SRV `mongodb://` connection strings against a TLS-required deployment (including every Atlas cluster),
  include `tls=true` (or the legacy `ssl=true` alias) explicitly. Do not rely on a deployment-side default for a
  production connection string; state the requirement in the connection string itself so a misconfigured
  non-TLS client fails to connect rather than silently connecting in the clear.
- Never embed credentials directly in a connection string checked into source control, CI configuration, or a
  sample's committed files. Every sample and integration test in this repository reads its connection string
  from an environment variable (`MONGODB_URI`; the samples' own guide is `dotnet/samples/README.md`). Without one, the samples use a
  server on the same machine, without credentials. The [threat-model](dotnet-threat-model.md) and
  [telemetry](dotnet-telemetry.md) documents both confirm connection strings are never logged.
- When a deployment requires a client certificate (mTLS) or a custom certificate authority, configure it through
  `MongoClientSettings.SslSettings`/the connection string's `tlsCertificateKeyFile`/`tlsCAFile` options before
  constructing the `MongoClient` whose database this project's constructors take; this project does not need, and does not
  provide, its own certificate-loading mechanism.

## Atlas network-access requirements

- An Atlas project's Network Access list (IP access list or, for AWS/Azure/GCP-hosted applications, VPC/Private
  Endpoint peering) must permit the application's egress network before any connection -- including this
  project's own credential-gated integration tests and samples -- can succeed. This is an Atlas project
  configuration step outside this project's code and is not automated by anything in this repository.
- Prefer a Private Endpoint or VPC peering connection over a public IP access list entry for production
  deployments, to keep MongoDB traffic off the public internet entirely; TLS remains required regardless of
  network path.
- Database users backing this project's runtime and provisioner roles (see
  [dotnet-least-privilege.md](dotnet-least-privilege.md)) should be scoped to the minimum built-in or custom role
  needed for their purpose and rotated according to the owning organization's credential-rotation policy; this
  project does not manage Atlas database users or Network Access list entries itself.

## What this project does verify

- No source file, log call, telemetry tag, or metric dimension in this project ever contains a connection string
  or credential -- verified by the sentinel-secret redaction tests described in
  [dotnet-telemetry.md](dotnet-telemetry.md) and by the repository-wide secret scan added in
  `.github/workflows/dotnet-security.yml`.
- No constructor takes a connection string (`ConstructorTests`).
