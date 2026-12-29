# CLAUDE.md

Start here when working on **EarTrumpetNext** with Claude Code:

- Read `@AGENTS.md` for repository architecture, build/test commands, and red lines.
- Follow the inherited account-wide rules in
  [CONTRIBUTING.md](https://github.com/skypinglost/.github/blob/main/.github/CONTRIBUTING.md).

## Reminders

- **Plan & split early**: Propose a plan and logical splits before changes exceed `~400` lines (`>800` lines requires `**Why not split**` / `**拆分说明**` or maintainer `large-pr-ok`).
- **Run real build/test commands**: Execute the Windows x64 `.NET 10` commands in `@AGENTS.md` and report actual pass/fail counts (or state plainly in `**Not tested**` if unavailable).
- **Disclose AI use**: Fill `**AI use**` with `Claude Code`, the exact model name, and what it did.
- **Never conflate Fake-COM with real Win11**: Passing Fake-COM tests does not verify DWM Acrylic, Per-Monitor V2 DPI, real USB/Bluetooth hot-plug, or tray UX—list untested desktop items honestly under `**Not tested**`.
