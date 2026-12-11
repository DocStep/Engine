# Editor icons

Drop-in icon overrides for the editor's asset views (`AssetIcons`).

- One PNG per icon *kind*, named `<kind>.png`, 64×64 or any square size.
- A missing file falls back to the generated letter chip, so the set can be partial.
- Rebuild to copy these next to the executable, or point `ENGINE_EDITOR_ICONS` at another
  directory to try a set without rebuilding.
- Kinds: `folder`, `scene`, `prefab`, `material`, `shader`, `mesh`, `texture`, `hdr`,
  `font`, `audio`, `code`, `other`.
