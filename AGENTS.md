# AGENTS.md — Hibiki

Hibiki streams Windows 11 system audio to Android speakers over a trusted LAN.
The repo contains a C#/.NET 8 WPF sender (`pc-sender/`) and a Kotlin/Android receiver
(`android-receiver/`). Read [README.md](README.md) for the product overview.

## Read before touching code

- **Protocol changes**: read [docs/protocol.md](docs/protocol.md) first. Protocol v1 is
  **frozen**. `LAN-SPEAKER` (discovery magic), `LSPK`, `LSNK`, ports, header layouts and
  field names are legacy wire identifiers and must not change during a rename or refactor.
  Any incompatible change requires a new protocol version plus updates to the spec,
  `tools/generate_test_vectors.py`, `docs/test-vectors.json`, and both test suites.
- **Build / release / signing**: read [docs/development.md](docs/development.md) before
  changing workflows, Gradle signing, or release steps.
- **User-facing behaviour**: usage docs live in [docs/index.md](docs/index.md); keep
  README concise and put detail in `docs/`. The GitHub Wiki mirrors `docs/`.

## Commands and completion criteria

Run from the repository root unless noted. CI is the standard environment.

| Task | Command | Done when |
|---|---|---|
| PC tests | `dotnet test pc-sender/Hibiki.sln -c Release` | 448 passed, 0 failed |
| PC run | `dotnet run --project pc-sender/Hibiki/Hibiki.csproj` | Window opens; see title-bar note below |
| Android tests | `cd android-receiver; gradle testDebugUnitTest --no-daemon --stacktrace` | 79 tests pass (JDK 17, Gradle 8.9, Android SDK) |
| Android debug | `cd android-receiver; gradle assembleDebug --no-daemon --stacktrace` | `app/build/outputs/apk/debug/app-debug.apk` exists |
| Vectors | `python tools/generate_test_vectors.py` | Regenerated `docs/test-vectors.json` has no diff unless the vector source changed |

- The repo intentionally has **no Gradle Wrapper**. Use Gradle 8.9 directly; do not add
  `gradlew` or `gradle-wrapper.jar`.
- Tests read `docs/test-vectors.json` in place (project/resource link), never a copy.
- This workspace may have a bundled .NET SDK under the gitignored `.dotnet/`; use
  `.\.dotnet\dotnet.exe` if `dotnet` is not on `PATH`.
- Local Android builds need JDK 17 + Android SDK Platform 34 + Build-Tools; if unavailable,
  push and let GitHub Actions verify.

## Commit conventions (caveman-commit)

Format: `<type>(<scope>): <imperative summary>` (scope optional). Types: `feat`, `fix`,
`refactor`, `perf`, `docs`, `test`, `chore`, `build`, `ci`, `style`, `revert`.

- Imperative mood ("add", "fix", "align"), no trailing period, ≤ 50 chars when possible,
  hard cap 72. No emoji and no AI attribution trailers.
- Write the subject for the diff; explain *why* only in the body. Bodies wrap at 72 columns,
  use `-` bullets, and are required for breaking changes (`!` + `BREAKING CHANGE:`),
  security fixes, migrations, and reverts. Put `Closes #N` / `Refs #N` at the end.
- Scopes in use: `pc`, `android`, `ui`, `docs`, `readme`, `test`, `ci`, `build`, `git`.
- Author identity: `Serina765P <160474465+Serina765P@users.noreply.github.com>`.
- Do not rewrite pushed history without an explicit maintainer request. When asked, keep
  a local backup ref and push with `--force-with-lease`.

Examples:
- `fix(pc): align diagnostics button with caption buttons`
- `fix(android): write FLOAT32 audio through float[] overload`
- `ci: add signed dual-platform release workflow`

## Invariants and gotchas

- **Title bar layout**: keep `VerticalContentAlignment="Center"` on the main-window
  `ui:TitleBar` together with the local 48 px `TitleBarButton` style. The centered band
  aligns the title, diagnostics pill and caption glyphs; the 48 px caption buttons keep
  their hit area on the window's top edge. Verify with UI Automation that all four buttons
  share a vertical center and caption buttons start at y = 0.
- **Android identity**: application ID and namespace are `io.github.serina765p.hibiki`.
  Changing either is a breaking change requiring a one-time uninstall on devices.
- **Versioning**: the release tag (without `v`) is `versionName` / .NET `Version`;
  Android `versionCode` comes from the release workflow's `run_number`. Never hard-code a
  decreasing `versionCode`.
- **Secrets**: never commit a keystore, store/key passwords, or `.p12`/`.b64` files. CI
  signing uses the repository secrets `ANDROID_KEYSTORE_BASE64`,
  `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS`, `ANDROID_KEY_PASSWORD`. The maintainer
  keeps the only keystore copy outside the repo; losing it breaks future upgrade installs.
- **Releases**: only maintainers create releases; a release is a pushed `v*` tag handled
  by `.github/workflows/release.yml`. Tags containing `-` (for example `v0.1.0-beta.1`)
  publish as pre-releases with `Hibiki-<version>-win-x64.exe`,
  `Hibiki-<version>-android.apk`, and `SHA256SUMS.txt`.
- **Build outputs** (`bin/`, `obj/`, `pc-sender/publish/`, `dist/`, `.apk`) are ignored
  and must stay out of git. The Windows exe is intentionally not Authenticode-signed.
- **UI language**: user-facing strings in both clients are Simplified Chinese; keep code
  identifiers and log messages in English unless a string is shown directly to users.
