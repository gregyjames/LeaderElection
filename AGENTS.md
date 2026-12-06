# Agent Guidelines

This repository uses `release-please` to automate versioning (`v*.*.*`), `CHANGELOG.md`
generation, GitHub Releases, and NuGet publishing from git commit history on `main`.

## Conventional Commits

All commits **must** follow the [Conventional Commits](https://www.conventionalcommits.org/)
specification so `release-please` can parse them accurately:

```text
<type>[optional (scope)][!]: <description>

[optional body]

[optional footer(s)]
```

### Commit Types & Release Impact

| Type | Release Impact | When to Use |
| :--- | :--- | :--- |
| `fix:` | Patch (`0.0.x`) | Bug fixes and runtime dependency updates |
| `feat:` | Minor (`0.x.0`) | New backwards-compatible features or public APIs |
| `<type>!:` / `BREAKING CHANGE:` | Major (`x.0.0`) | Breaking changes (use `!` after type/scope or footer) |
| `docs:` | None | Documentation changes only |
| `chore:` | None | Maintenance, repo config, or non-release tasks |
| `ci:` | None | GitHub Actions workflows and CI configuration |
| `build:` | None | Build system, Taskfile, or dev/CI dependency updates |
| `refactor:` | None | Code restructuring with no behavior or API change |
| `test:` | None | Adding or updating tests only |
| `style:` | None | Formatting or whitespace changes (e.g., CSharpier) |

### Rules for Agents

- **Write user-facing subjects for `feat:` and `fix:` commits.** They appear directly in
  `CHANGELOG.md` and GitHub Release notes.
- **Never use `feat:` or `fix:` for CI, docs, test-only, or internal tooling changes.** Doing so
  will trigger an unintended NuGet release.
- **Use optional scopes when helpful** to identify the affected package or area (e.g., `core`,
  `redis`, `blob`, `distributed`, `fusion-cache`, `s3`, `postgres`, `deps`).
- **Keep PR titles Conventional Commit compliant** as well, since squash merges use the PR title.
- **Do not manually edit `.release-please-manifest.json` or `CHANGELOG.md`.** Both are managed
  automatically by `release-please`.
- **Do not add `Release-As: x.y.z` footers** unless explicitly instructed by the user.
