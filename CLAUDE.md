# FileHorizon

Architecture, layout, naming and coding conventions live in [.github/copilot-instructions.md](.github/copilot-instructions.md). Follow them. Where it says .NET 8, the repo now targets .NET 10.

## Commits and PRs

- Conventional commits (`feat`, `fix`, `chore`, ...), as described in section 15 of the file above. Mark breaking changes with `!` or a `BREAKING CHANGE:` footer.
- The PR title becomes the release note line, so write it for a reader of the changelog: say what changed for users, not how. Squash merges keep the PR title.
- Label every PR before merge. Release notes are grouped by label (`.github/release.yml`):
  - `breaking-change`: config keys, option names, destination or source behavior, or CLI flags changed incompatibly.
  - `enhancement`: new feature. `bug`: fix. `documentation`: docs only.
  - `tech-debt` or `dependencies`: refactors, build changes, package bumps.
  - `ignore-for-release`: keep out of the notes.

## Versioning and releases

- The version comes from git tags via MinVer. Never hand-edit a version in csproj or props files.
- Tags are `vMAJOR.MINOR.PATCH`, created on `main` only. Pre-releases use a suffix such as `v1.0.0-rc.1`.
- Pushing a `v*` tag triggers `.github/workflows/release.yml`, which creates the GitHub release with generated notes. See "Releasing" in the README.
- Below 1.0: bump minor for features or breaking changes, patch for fixes only.
- Configuration keys are the public API. Renaming or removing one is a breaking change: label it `breaking-change` and update the README.
- Do not create or push tags unless the user asks.
