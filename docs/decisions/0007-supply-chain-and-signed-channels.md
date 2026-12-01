# ADR 0007: Signed Release Channels, Prebuilt Verification, and Export Sandbox

- **Status:** Accepted

## Context

External server operators and players download releases, patch channels, and prebuilt client DLLs directly from GitHub. In addition, `Ro3Emu.DataExport` executes Lua bytecode extracted from game client files on the operator's or player's machine. Without cryptographic verification and sandboxing, a tampered channel manifest, stale prebuilt DLL, or hostile Lua chunk could compromise hosts or players.

## Decision

1. Sign patch-repository channel manifests (`channels/*.json`) with RSA-3072 and verify them in `Ro3Emu.Patcher.RepositoryClient` whenever a channel public key is pinned (an operator's launcher pins one); reject untrusted or tampered channels. The server's self-updater and RO3Emu's own launcher take releases from GitHub and check each asset against the SHA-256 digest GitHub lists for it.
2. Record SHA-256 hashes of `prebuilt/client` DLL inputs and outputs (`source.sha256`), verify them in CI (`client-stamp.ps1 -Check`), and protect `prebuilt/**`, `.github/**`, and `tools/release/**` with `CODEOWNERS`.
3. Restrict `.github/workflows/release.yml` to `main`/tags, pin its third-party actions by commit SHA, publish `SHA256SUMS`, and generate GitHub build provenance attestations (`attest-build-provenance`).
4. Sandbox the Lua 5.4 VMs in `Ro3Emu.DataExport` that run client bytecode by stripping `os`, `io`, `debug`, `package.loadlib`, `dofile` and `loadfile`, and restrict `UrlRewrite` to `http`/`https` schemes.

## Consequences

- Tampered channel manifests, mismatched prebuilt DLLs, and dangerous Lua primitives fail closed.
- Every published release artifact can be independently verified via `SHA256SUMS` and provenance attestation.
