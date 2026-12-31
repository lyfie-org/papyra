# Release notes

Every release has one file: [`.github/release-notes/vX.Y.Z.md`](release-notes/).
That file **is** the GitHub release body.

1. Write `vX.Y.Z.md` and its screenshots **before** releasing, and get both onto
   `main`. **Prod Release** stops at once if a release with something new has no
   screenshot (see below).
2. **Prod Release** uses the file as it is. Only a patch with fixes and no `feat:`
   commits may go without one; it then drafts from the commit subjects.
3. **Release Notes** workflow runs on every later push of the file (or run it by hand with a tag,
   or empty for every file) and copies the file into the GitHub release.

## Screenshots (required)

Every release that brings something new shows it, as Immich does: one picture per
highlight, next to the text about it.

- **Required** for every minor and major release, and for a patch whose notes have
  Highlights or Features. A fixes-only patch needs none.
- Files live in `.github/release-notes/media/vX.Y.Z/`, named for the feature, in a
  light and a dark version: `due-dates-light.png`, `due-dates-dark.png`.
- Taken from the version being released, with made-up data only. No real notes,
  names, addresses, keys or server addresses.
- PNG, under 400 KB each. A whole screen is 760 wide in the notes; a single panel
  420 to 480.
- Link them by the release tag, with alt text that says what is shown:

```html
<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/lyfie-org/papyra/vX.Y.Z/.github/release-notes/media/vX.Y.Z/name-dark.png">
    <img src="https://raw.githubusercontent.com/lyfie-org/papyra/vX.Y.Z/.github/release-notes/media/vX.Y.Z/name-light.png" alt="What the picture shows" width="760">
  </picture>
</p>
```

Pictures added after a release is tagged are linked with `main` in place of the
tag, because the tag does not hold them.

Check before releasing: `bash .github/scripts/check-release-notes.sh vX.Y.Z minor`

## Format

Keep it short and user-facing — what changed for the person using Papyra, not
how it was built. One line per bullet. Drop any section with nothing in it.

---

```markdown
One plain line: what this release is about.

### ⚠️ Breaking changes
- What changed and what to do before pulling.

### 🌟 Highlights
- **Feature.** A sentence on what you can do now.

### 🚀 Features

#### Feature name

<p align="center">screenshot, as above</p>

- …

### ✨ Improvements
- …

### 🐛 Fixes
- …

### 🔒 Security
- …

### 🧰 Self-hosting
- New env vars, volumes, migrations — `PAPYRA_SOMETHING`: what it does.

**Upgrade:** `docker compose pull && docker compose up -d` · **Full changelog:** [vPREV...vX.Y.Z](https://github.com/lyfie-org/papyra/compare/vPREV...vX.Y.Z)
```

Use **Highlights** only for a headline feature (one or two per release, max).
A one-fix release is just the summary line and a `### 🐛 Fixes` list.
