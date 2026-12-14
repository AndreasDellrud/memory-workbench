# Optional Claude Code advisors

The provider ID is `claude`. Neither role allows it by default. Workbench needs
no Claude installation, account or subscription for its existing workflows.
Only enable a role if its data may leave the machine. The curator sends
candidate memories, evidence references, scope vocabulary and relevant active
records. Tag backfill uses the same role. The Tier 2 verifier sends claims and
bounded Git excerpts for mapped projects. A fallback can receive the same input.

## Service setup

1. Use a native Linux API host with a trusted standalone Claude Code executable,
   `/usr/bin/bwrap`, GNU `/usr/bin/timeout`, working user namespaces, system CA
   certificates and approved outbound access. Check `claude --help` against
   the [CLI reference](https://code.claude.com/docs/en/cli-reference). Require
   support for all flags below. Account switchers and shell wrappers that need
   your interactive home are unsuitable.
2. In the API service's secret environment, supply exactly one of the following.
   Keep the value out of dashboard requests, command lines and repository files.
   - `MWB_CLAUDE_CODE_OAUTH_TOKEN` supplies `CLAUDE_CODE_OAUTH_TOKEN` for an
     approved Claude Code account using a token from `claude setup-token`.
   - `MWB_CLAUDE_API_KEY` explicitly selects API billing through Claude Code by
     supplying `ANTHROPIC_API_KEY`. API access and Claude subscription access
     are separate. Check your organization's [authentication policy](https://code.claude.com/docs/en/authentication)
     and plan before use. Ambient CLI logins and ordinary API environment
     variables are excluded. Both roles share the selected service identity.
3. Configure each authorized role independently. For example, to prepare only
   the curator and preserve the standard choices, set these service variables.

   ```text
   SemanticCurator__AllowedProviders=agy,codex,claude
   SemanticCurator__Executables__claude=/opt/approved/claude
   SemanticCurator__ClaudePublicModels=sonnet,opus
   ```

   Use the `Verifier__` prefix for the other role and preserve its
   `ScopeRepositories` mappings. Restart the service after configuration changes.
   A role's original `Executable` override takes precedence for its configured
   provider. The default executable path is `/usr/bin/claude`.
4. Open **Providers** and choose **Claude Code** as primary or optional fallback.
   Save the role. Its service setting `Enabled` must also be true for execution.
   Without a saved preference, set the role's `Provider` to `claude` and leave
   `Model` empty for the CLI default. Remove `claude` from the allowlist to
   revoke it for subsequent jobs. Running jobs retain their selections.

## Discovery and limits

The picker, save and startup paths make no Claude requests. Local executable
checks cannot confirm sandbox permissions, sign-in or model entitlement. This
adapter has no supported Claude Code model discovery command. It never uses the
Anthropic API model catalog to infer access. **Provider default** omits the model
flag. The optional comma-separated `ClaudePublicModels` exposes up to 32 distinct
unverified public identifiers per role. Use `sonnet`, `opus`, `haiku` or lowercase
`claude-` model IDs. Never put secrets or private deployment names here.
Explicit models must be listed for the role, including models configured
directly in the service. Removing a model invalidates that choice for new jobs.

Each invocation uses a fresh PID and IPC namespace, temporary home and CLI
configuration, and read-only mounts for the executable, `/usr`, DNS and CA
files. Keep private data outside those paths. Networking remains available to
the trusted CLI. This is separate from network egress control. Use only where
the isolated environment complies with managed policy. Claude Code may retain
managed policy and built-in behavior even in safe mode.

The CLI receives text over stdin with `--print`, `--output-format json` and
`--json-schema`. Workbench requires a successful result with
[`structured_output`](https://code.claude.com/docs/en/headless), validates its
shape, then applies normal ID, tag and exact citation checks. The command uses
`--restricted`, `--safe-mode`, `--tools ""`, `--permission-mode dontAsk`,
`--permission-prompts none`, `--disable-slash-commands`, empty setting sources,
disabled hooks, strict empty MCP configuration and `--no-session-persistence`.
No repository or interactive home is mounted separately.

Curator output is capped at 256 KiB and verifier output at 32 KiB including
the result envelope. Role timeouts are clamped to 5–180 and 1–60 seconds
respectively. Missing credentials, unsupported flags, sandbox errors, timeouts
and malformed responses yield no advice. Raw diagnostics and result envelopes
stay out of logs and dashboard status. The dashboard records attempts, which
can include a sandbox startup failure.

Quota fallback defaults to off. Claude can receive a fallback from another
allowed provider. In the other direction the adapter recognizes only a
nonzero exit with empty stdout and the single stderr diagnostic
`Claude AI usage limit reached` (optional `Error: ` prefix). This conservative
match is fixture-tested. CLI versions emitting different messages or JSON
errors may never trigger fallback. Generic throttling and login failures do
not qualify. Validation used synthetic executables only.
