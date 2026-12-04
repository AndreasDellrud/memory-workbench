# Canonical Proxmox Hosting and Multi-Client Access (2026-12-04)

**Status:** Proposed direction (architectural note; not yet migrated or deployed).  
**Related docs:** [Workstation profile](workstation-profile.md), [Docker & Podman quickstart](docker-quickstart.md), [Companion API](companion-api.md), [Backup & restore](backup-restore.md).

## 1. Context and problem

Memory Workbench currently runs on the `omarchy` desktop workstation (`127.0.0.1:5117` + local PostgreSQL). As the personal AI ecosystem splits across three distinct agents and hosts—**Evelyn** (workstation engineering collaborator on `omarchy`), **Lizzy** (24/7 homelab operations agent on `mgmt01`, a Raspberry Pi 4 on SD storage), and **Ada / Gemini** (external cloud agents for mobile, voice, and consumer admin)—keeping the canonical memory store on a single desktop creates an availability mismatch:

- **Desktop-only (`omarchy`)** makes Memory Workbench unavailable whenever the workstation is powered off or asleep, breaking 24/7 continuity for Lizzy and external clients.
- **Running a second independent MWB on `mgmt01`** either introduces cross-host replication/drift if scopes overlap, or puts PostgreSQL WAL write amplification on a Raspberry Pi 4 SD card.

## 2. Proposed topology: Single canonical MWB on Proxmox + ZFS

Host one canonical Memory Workbench instance (`.NET 11` API + PostgreSQL) on **Proxmox backed by ZFS**, rather than splitting or replicating databases across hosts:

- **Durability and preservation:** All accumulated personal and project knowledge lives on ZFS with scheduled snapshots, backups, and tested `backup-restore` recovery—not on a single desktop drive or Pi SD card.
- **Single source of truth, zero replication:** Evelyn, Lizzy, and authorized external clients all read from the same canonical store and appear in one UI and Statistics dashboard, avoiding split-brain drift.
- **Graceful out-of-band degradation:** `mgmt01` remains independent for deterministic capability brokering and live homelab telemetry. If Proxmox goes down, `mgmt01` / Lizzy stays operational locally and simply runs without historical MWB context until Proxmox returns.

```text
  Evelyn (omarchy) ──────┐
  (LAN / Tailscale)      │
                         ▼
  Lizzy (mgmt01) ───────►  Canonical Memory Workbench (Proxmox + ZFS)
  (LAN, Homelab-only)    │  - Single .NET 11 API + PostgreSQL
                         │  - Streamable HTTP MCP (/mcp) + REST (/api/context)
  Ada / Gemini (Cloud) ──┘  - CompanionAccess principal-scoped grants
  (Caddy/Authentik HTTPS,     - Retrieval stats & audit visibility
   read-only personal)
```

## 3. Principal-scoped multi-client access

Authorization and scope visibility must be enforced strictly by authenticated client principal (via `CompanionAccess`), never by self-declared agent identity:

| Client / Principal | Transport | Allowed Scopes | Write Authority | Notes |
| --- | --- | --- | --- | --- |
| **Evelyn** (`omarchy`) | Private LAN / Tailscale | `personal`, enrolled engineering projects (`AgentOS`, `Memory Workbench`, `Axiom`, `Svea Rike`, `Homelab`) | Full owner / workstation workflow | Primary daily engineering collaborator |
| **Lizzy** (`mgmt01`) | Private LAN | `Homelab` only | `Homelab` observations (when Stage 2/3 loop exists) | Never granted `personal` or work/engineering scopes |
| **Ada (ChatGPT Dot) / Gemini** | External HTTPS via Caddy + Authentik (`/mcp`) | `personal` (and explicitly allowlisted safe scopes only) | **Read-only by default** (or strictly unverified `Pending` observations at most) | Never granted `Axiom`/work scopes or sensitive `Homelab` topology; revocable per client |

### Security and governance invariants
- **No silent external writes:** Cloud clients (Ada, Gemini) must not be able to overwrite, retire, or auto-verify canonical memories.
- **Full retrieval visibility:** Every external read through `/mcp` is recorded in `RetrievalStatistics` (`Mcp` channel, per-scope hit/abstention counts, last-read timestamps) so external usage is inspectable in the Statistics dashboard.
- **Explicit exclusions:** Credentials, Vaultwarden/Actual/Authentik admin details, and work-restricted scopes (such as `Axiom`) remain strictly outside external client grants.
- **Ingress failure domain:** External access for Ada/Gemini depends on Caddy/Authentik ingress (and Proxmox availability), whereas LAN/Tailscale access for Evelyn and Lizzy does not depend on external ingress.

## 4. Semantic curation on headless Proxmox

The container runtime image intentionally omits host-authenticated LLM CLIs (`agy`, `codex`, `copilot`). On a headless Proxmox host:

- **Default:** Run with **deterministic curation** (`SemanticCurator__Enabled=false`) out of the box—zero CLI token maintenance inside containers.
- **Future enhancement:** If server-side LLM semantic curation is wanted on Proxmox later, add a direct HTTP API curator provider (bounded, read-only, allowlisted) rather than mounting interactive CLI auth sessions into the container.

## 5. Prerequisites before migrating (deferred until needed)

1. Verify `scripts/backup-restore` export/import cleanly from `omarchy` to a fresh Proxmox ZFS-backed PostgreSQL container.
2. Configure distinct per-principal `CompanionAccess` credentials (`evelyn`, `lizzy`, and optional external read-only clients) with exact scope allowlists.
3. Update `omarchy` (`AGENTOS_MWB_BASE_ADDRESS`) and `MWB_ALLOWED_HOSTS` for the Proxmox LAN/Tailscale hostname.
4. Validate Remote MCP (`/mcp`) + Caddy/Authentik authentication compatibility during the Ada (Dot) / Gemini Remote MCP spike before enabling external cloud access.
