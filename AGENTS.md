# Project guidance

Helpful shortcuts:
- Development setup and conventions: [Development Guide](doc/DEVELOPMENT_GUIDE.md).
- Contribution requirements, including AI code acceptance: [Contributing](doc/CONTRIBUTE.md).
- Startup, assembly loading, and injectors: [Preloader and Injectors](doc/PRELOADER.md).
- Mod formats and other documentation: [README](README.md#topics).

## AI rules

- Commits containing AI-assisted changes must include a GitHub co-author trailer in the commit message:
  ```text
  Co-authored-by: <name> <email>
  ```
  Use the AI service's co-author identity and an email associated with its GitHub account when available.

## Project guardrails

- **Separate runtimes cleanly behind interfaces;** avoid static mutable state and singletons.
- **Never use .NET reference assemblies:** always build against Unity-provided `.NET` assemblies so decompilation, injectors, and publicizers fail fast if runtime internals diverge.
- **Keep `ModTek.Common` and `ModTek.Preloader` minimal:** never pull game/mod assemblies or heavy dependencies into them.
- **Keep `.github/workflows/mod-builder.yml` backwards-compatible:** downstream mods import it directly (preserve existing inputs, secrets, and defaults).
- **Follow `.editorconfig` and `format.sh`.**
- **Keep docs scoped to their own component:** link out to external tools instead of duplicating their docs.
