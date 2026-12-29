---
name: teststand-rules
description: Rules for ANY work on NI TestStand sequence files through the TestStand MCP tools - building sequences from a flowchart or description, inserting and editing steps and properties, flow control (If, loops, Select/Case), rebuilding, migrating or cloning .seq files, comparing and verifying files, LabVIEW .lvlibp steps, configuring step modules, running sequences headless, and the sequence analyzer. Load it before the first TestStand tool call.
---

# TestStand rules

## Never do

- Never use `Goto` or `Label` for control flow. Use the `NI_Flow_*` step types (`NI_Flow_If`, `NI_Flow_While`, `NI_Flow_For`, `NI_Flow_Select`, ...): they are structured and survive later edits.
- Never load a `.lvlibp` pane by any route: the in-process load kills the server and the isolated worker only times out. Clone it with `copy_step_module` or the `import_sequence_file` default.
- Never accept a rebuild on the diff alone. Run `diff_sequence_files` for the content AND `audit_type_consistency` for the type registry (the file's type definitions with their attach state); the diff cannot see type conflicts.

## Finding and calling the tools

This applies when the tools come from the MCP server; on the command line, `--call` reaches every tool.

- Only the everyday tools are listed. `find_tools` finds the others, over 200, by a few words, for example `change numeric limits`. Search before you conclude that something cannot be done. A tool that these rules name but that is not listed is reached the same way.
- Call a tool that only reads through `read_tool`: the user is not asked. Call any other through `run_tool`: the user is asked. `find_tools` says which one to use.
- A tool that only reads needs the sequence file to be open. Open it with `open_sequence_file` first, use the same path, and close it only when you have finished reading.
- The first tool call starts TestStand with the environment from the server's settings. If the file needs another environment, make `connect_engine` with `tsenv_path` the very first call.
- The target is TestStand 2017. It has no Python adapter, Sweep Loop or Stream Loop.

## Details

- [references/rebuild.md](references/rebuild.md) - rebuilding, migrating and cloning `.seq` files, file format, `.lvlibp` panes, verification.
- [references/sequence-design.md](references/sequence-design.md) - flow-control structure, Select/Case blocks, default step type, step types.
- [references/headless-and-tools.md](references/headless-and-tools.md) - headless limitations, variables and expressions, validation, analyzer, live debugging, environments.
- [references/tool-contracts.md](references/tool-contracts.md) - how the write tools behave: enums, step and property-node editing, module configuration, prototype loading, .NET steps, bulk writers.
