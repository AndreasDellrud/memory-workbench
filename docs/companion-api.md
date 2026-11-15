# Restricted companion API

This document describes the local HTTP contract for a companion agent. It is
fixture-tested; it does not represent live joint acceptance with an AgentOS
consumer. The AgentOS lead owns consumer integration.

## Enrollment and startup

Restricted mode is enabled by a present `CompanionAccess` configuration section
with `Mode` exactly `Restricted` and at least one distinct grant. If the section
is absent, the API is unprotected for standalone development. A present but
invalid section fails startup; it never falls back to unprotected mode.

Each grant binds one exact `Caller`, `Project`, and non-empty list of exact
`SourceIds` to a configured SHA-256 digest. The digest is SHA-256 over the
UTF-8 bytes of the 64-character hexadecimal bearer token. Configure only the
digest; do not put the bearer token in application configuration. This is a
shape-only example with a non-enrolled placeholder digest, not a usable
credential:

```json
{
  "CompanionAccess": {
    "Mode": "Restricted",
    "Grants": {
      "example-only": {
        "Caller": "EXAMPLE_CALLER",
        "Project": "EXAMPLE_PROJECT",
        "SourceIds": [ "EXAMPLE_SOURCE_ID" ],
        "TokenSha256": "0000000000000000000000000000000000000000000000000000000000000000"
      }
    }
  }
}
```

No token generation, enrollment, or secret distribution is performed by this
API or this document. Enrollment and private credential handling remain
deployment responsibilities. Grants are loaded at startup; narrowing a grant
or rotating a credential requires restarting the API.

## Shared request rules

Restricted responses carry
`Memory-Workbench-Contract: memory-workbench-companion-v1` and
`Cache-Control: no-store`. Supply exactly one `Authorization: Bearer <token>`
header, where `<token>` is 64 hexadecimal characters. Requests must arrive over
a loopback connection. `GET /health` is allowed without a bearer token from
loopback; it does not establish readiness of any consumer workflow.

The grant's caller, project, and source IDs are exact values: they are not
trimmed or case-folded. Context requests must use the grant's exact project.
Submission `SubmittedBy` and `Project` must equal the grant's values, and its
evidence `SourceId` must be in the grant. Submission references and stored
memory references are authorized recursively under the same grant. Context
retrieval is denied as a whole if any returned candidate or memory, including
its required references, falls outside the grant.

Duplicate JSON properties are rejected. A submission request body is limited
to 64 KiB. Unexpected failures in restricted mode return a generic error
without internal exception details.

Source IDs and caller fields are scope assertions, not proof of source
authenticity or caller identity beyond possession of the bearer credential.
This credential grants memory access only; it does not grant owner authority,
instruction authority, execution authority, or permission to make owner
corrections.

## Endpoints

### `GET /api/context?project=<exact-project>`

Returns the composed context for the grant's project, using the project-context
response shape. Alongside current context, the response includes a
`supersededMemories` array of same-project historical claim records that
preserve the original rationale and provenance after correction. These entries
are never current and must never be used as a basis to avoid abstaining when
current context is absent. An expired superseded claim remains superseded; it
is not relabeled stale. The query must contain only one `project` parameter.
No fuzzy or cross-project lookup is performed.

The restricted query reads at most 101 candidates and 101 memories before
checking the combined count. If that count exceeds 100, it returns a bodyless
`413 Content Too Large`. It also returns bodyless `413` if the serialized UTF-8
JSON response exceeds 256 KiB. The API does not paginate or truncate this
response.

### `POST /api/memory/submissions`

Accepts a JSON `AgentMemorySubmission` with required fields `SubmissionId`,
`Project`, `Text`, `SubmittedBy`, `Kind`, and `Evidence`; `Evidence` requires
`SourceType`, `SourceId`, and `Locator`. Optional fields are `Sha256` on
evidence, `Uncertainty`, `RelatedMemoryId`, `VerificationOutcome`, and
`ValidUntilUtc`. Enum values use their string names. The submission project,
caller and evidence source must match the grant. A stable submission ID with
the same payload is idempotent; reusing it with a different payload returns a
conflict.

When the record is stored but maintenance scheduling is unavailable, the API
returns `503 Service Unavailable` with an outcome containing the `Memory`
record; that response confirms the record was retained. Retry with the same
submission ID and identical payload so the operation remains idempotent and
maintenance can be scheduled. A `503` without a `Memory` receipt does not imply
that the submission was retained. A successful scheduling request returns
`202 Accepted` with the submission outcome and a `Location` value. That
location points to `/api/memory/{id}`, which is deliberately outside the
restricted route allowlist; clients must not follow it as an authorized status
endpoint. Keep the returned memory ID and reconcile through
`GET /api/context`.

A `403` may also occur after a submission was retained if the resulting memory
or its provenance references fail the grant check. Without a response payload
containing the `Memory` receipt, treat whether the write occurred as unknown.
Resolve the scope/policy issue, then retry only the same submission ID and
identical payload; idempotency prevents a duplicate record.

## Status meanings

| Status | Meaning |
| --- | --- |
| `202 Accepted` | Submission is stored and maintenance was queued. |
| `400 Bad Request` | Query shape, JSON, or submission fields are invalid. |
| `401 Unauthorized` | Bearer credential is absent, malformed, or unrecognized. |
| `403 Forbidden` | Request is non-loopback, route is not allowed, or grant scope/reference checks fail. A post-write provenance denial does not prove that no record was stored. |
| `409 Conflict` | The submission ID already exists with a different payload. |
| `413 Content Too Large` | Context count/serialized response limit or submission body limit exceeded. Context limit responses are bodyless. |
| `503 Service Unavailable` | Maintenance scheduling failed. A response containing `Memory` confirms retention; without it, retention is not implied. |

## Deployment boundary and excluded routes

Deployment remains unaccepted. The listener must be explicitly configured for
loopback. The request connection's remote-loopback check is not server
authentication, TLS, or protection from an unrestricted process running under
the same user ID. Do not run an unprotected API instance against the same
database alongside a restricted instance. Do not copy keys between agents or
perform private grant enrollment as part of consumer integration. The count
limit `413` is evaluated before source authorization and can disclose coarse
project occupancy (more than 100 records) versus `403`, though it returns no
records or provenance text. The integrator accepts this only for the
experimental synthetic slice; it is not suitable for protected private
deployment, and the API does not promise uniform nondisclosure of metadata.

Restricted mode has a closed route allowlist: only the two endpoints above and
loopback `GET /health` pass the middleware. MCP, admin, UI/static-file, import,
diagnostic, and other API routes are unavailable in restricted mode, even when
a valid companion bearer is supplied. Agent-memory deletion is not implemented;
source-archive deletion is a separate feature and does not delete agent memory.
