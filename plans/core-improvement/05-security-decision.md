# 05 – Security: Decision

Sub-plan of [00-overview.md](00-overview.md), phase 5. Decision D4: **moved to `FeatureLoom.Web`** (2026-12-29).

## Decision
- Security moved from `FeatureLoom.Core/Security` to `FeatureLoom.Web/Security` (`git mv`, namespace `FeatureLoom.Security` unchanged, no API change). Solution builds, test suite unaffected (no Security tests existed).
- Rationale: only consumer is Web; the only known production user is one local, non-public project on an outdated FeatureLoom version that needs a major rework anyway; `CertificateBuilder` is not used outside tests/samples.
- No hardening in Core. The security topics are re-done in the ASP.NET-based Web redesign (D9 in the overview): built on ASP.NET Core authentication/identity, connected to Core concepts via extensions/builders, in a separate package.
- Until then, issues S1–S6 below stay documented here and are not fixed (low priority, no public-facing use). Exception: A9 in [01-bugs.md](01-bugs.md) is fixed anyway because it is a Core bug.
- Known issues to keep in mind for the redesign: versioned credential format (S2), constant-time comparison (S1), current PBKDF2 parameters (S3), session ids never used as raw storage keys (S4).

## Facts (before the move)
- Content (12 files, ~1190 lines): `Identity`, `IdentityGroup`, `IdentityRole`, `Session`, `ItemAccessHelper`/`IItemAccess` (permission checks), `ICredentialHandler` + `UserNamePasswordPBKDF2Handler`/`StoredCredential`/`UsernamePassword` (password hashing), `CertificateBuilder` (self-signed certificates).
- Only consumer: `FeatureLoom.Web` (login, signup, logout, session cookie, IAM handler, Azure AD login). Nothing else in Core uses it.
- 0 % test coverage, 0 % XML comments, no manual.
- Persistence uses the old Storages → has to be migrated to the Object Storage anyway (storage-revamp phase 3).

## Known issues
| # | Issue | Severity |
|---|---|---|
| S1 | Password hash compared with ordinary string equality (`StoredCredential.CheckProperty`) → not constant time | medium |
| S2 | Hash algorithm and hash length are not stored with the credential: netstandard2.0 builds use SHA1, netstandard2.1 SHA256 → stored credentials are not portable between builds, and changing the configured algorithm silently breaks all logins | high (design) |
| S3 | SHA1 PBKDF2 on netstandard2.0 (only a log warning); 100 000 iterations for SHA256 is below current OWASP guidance (600 000) | medium |
| S4 | Session ids from the cookie are used as storage URIs; with the `TextFileStorage` root-check bug (A9 in [01-bugs.md](01-bugs.md)) this may allow reading files outside the session folder. To verify | high if confirmed |
| S5 | `CertificateBuilder`: ECDSA throws `NotImplementedException`; netstandard2.0 path commented out (BouncyCastle) | low |
| S6 | No review yet of session fixation/rotation, expiry enforcement, permission evaluation in `ItemAccessHelper` | unknown |

## Options considered
| Option | What happens | Pros | Cons |
|---|---|---|---|
| A. Keep in Core, harden | Fix S1–S6, versioned credential format, tests, docs, Object Storage migration | Feature stays available to all users | Highest ongoing effort; security code needs continuous review (algorithms, guidance, CVEs); Core takes responsibility for auth |
| B. Move to `FeatureLoom.Web` | Same hardening, but scoped to its only consumer | Core stays free of auth code; clear ownership | Same maintenance load, just in another package |
| C. Move to `FeatureLoom.Deprecated` | Web's auth handlers move along or are marked deprecated; users point to ASP.NET Core Identity / external IdPs (Azure AD handler already uses MSAL) | Lowest maintenance; honest about support level | Web loses built-in username/password login unless replaced |
| D. Split | Deprecate identity/session/password parts (C); keep only low-risk helpers (e.g. development certificate creation) where needed | Removes the risky parts, keeps useful tooling | Small extra move work |

## Original recommendation
**D** (deprecate identity/session/password parts). Chosen instead: **B without hardening for now**, because Web gets redesigned anyway and takes over the security topics (see Decision).

## Answers to the decision questions
1. Used in production only in one local, non-public project on an outdated FeatureLoom version; updating it needs a major rework anyway. No relevant user base.
2. Same project; no compatibility requirement for stored credentials/sessions.
3. `CertificateBuilder`: not used outside tests/samples (as far as known). TCP tests in phase 4 use BCL `CertificateRequest` instead.

## Steps
| # | Step | Status |
|---|---|---|
| 1 | Decision D4 | ✅ |
| 2 | Move `Security` to `FeatureLoom.Web/Security` (namespace unchanged), build solution | ✅ |
| 3 | Fix A9 (Core `TextFileStorage` root check), see [01-bugs.md](01-bugs.md) | ⬜ |
| 4 | Root README: list Security under FeatureLoom.Web (phase 6) | ⬜ |
| 5 | Web redesign incl. security (D9), separate plan later | ⬜ |
