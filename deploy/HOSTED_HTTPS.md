# Shared HTTPS backend deployment

`deploy/compose.https.yaml` is an optional, persistent single-service HTTPS
deployment template. Use an approved host and DNS name, with a certificate whose
chain and subject alternative name are trusted by mobile clients. It does not
provision hosting, PostgreSQL, Supabase, or provider credentials.

1. Apply the existing 20-track database migration plan with an authorized
   migration identity. Provision the restricted runtime and session roles in
   `TEAM_BACKEND_SETUP.md`. Configure the approved provider-current-session
   projection; a local session row alone is insufficient.
2. In a secret store outside Git, prepare a runtime environment file containing
   the applicable `ConnectionStrings__*`, `SupabaseAuth__ProjectUrl`,
   `SupabaseAuth__SigningAlgorithm`, `SupabaseAuth__Audience`,
   `SupabaseIdentity__PublishableKey`, `FinancialAuthority__ProviderIssuer`,
   `FinancialAuthority__ProviderSessionProjection`, feature enablement, and
   exact `Cors__AllowedOrigins__0` (plus numbered additional origins). Use
   `AccountSessions__Enabled=true` only when its writer, revision reader, and
   provider-current-session reader are configured. Keep Learning AI disabled
   until AI-PRIV-02 / TD-03 is approved and implemented.
3. Supply `ANDRIL_ENVIRONMENT`, `ANDRIL_RUNTIME_ENV_FILE`,
   `ANDRIL_TLS_PFX_PATH`, and `ANDRIL_TLS_PFX_PASSWORD` to Docker Compose through
   the host's secret mechanism. The PFX and environment file live outside Git.
   Set `ANDRIL_HTTPS_PORT` if the host does not expose 8443 directly.
4. Run `docker compose -f deploy/compose.https.yaml config` to validate the
   environment, then `docker compose -f deploy/compose.https.yaml up --build -d`.
   Restrict inbound access at the host firewall and restrict Admin CORS to the
   exact authorized web origins. Protect the certificate file and runtime
   environment file with host file permissions.
5. Run `scripts/development/Test-AndrilBackendConnection.ps1 -BaseUrl
   https://<approved-api-host>` from an authorized client. `/health/ready` must
   return ready before connecting Flutter or Admin. Set Flutter's
   `ANDRIL_API_BASE_URL` or Admin's `public/backend-config.json` to that origin.

The image's HTTP port remains for the existing local example; this compose
template binds only the HTTPS listener. Production routing, DNS, backups,
monitoring, certificate renewal, and provider provisioning are host decisions.
No hosted service or live connectivity is implied by this template.
