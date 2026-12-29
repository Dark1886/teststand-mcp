# TestStand MCP Server for the GitHub Copilot SDK

<p align="center">
  <img src="docs/images/teststand-mcp-as-sketch.png" alt="Pencil sketch of a smiling AI assistant robot pointing at a TestStand sequence with a check mark" width="320">
</p>

An [MCP](https://modelcontextprotocol.io) server that lets an agent built with the
[GitHub Copilot SDK](https://github.com/github/copilot-sdk) create, edit and run NI TestStand sequences.
The server has 256 tools but shows the agent 18: the everyday ones, and four that find and run the rest.

This is a fork of [Zuehlke/teststand-mcp](https://github.com/Zuehlke/teststand-mcp), developed by
[Zühlke](https://www.zuehlke.com/en/industries/industrial-sector). It targets 64-bit TestStand 2017 and only
the Copilot SDK.

> **Not yet verified:** this fork has not run on Windows, with TestStand 2017 or with a Copilot model. The
> original was tested with TestStand 2026 and asks for 2019 or later. NI does not list .NET 8, which this
> server runs on, for TestStand 2017.

---

## Prerequisites

| Requirement | Details |
|---|---|
| NI TestStand | 2017, 64-bit, installed and licensed |
| .NET | The .NET 8 SDK, x64. To run a finished build elsewhere: the x64 .NET 8 Desktop **and** ASP.NET Core runtimes |
| GitHub Copilot | An account the Copilot SDK can sign in with |

The code modules your sequences call (DLLs, .NET assemblies, LabVIEW) must be 64-bit too.

TestStand 2017 has no Python adapter, Sweep Loop or Stream Loop; they
[came with 2019](https://www.ni.com/docs/en-US/bundle/teststand/page/teststand-2019-changes.html). The gateway
hides the Python tool, and `validate_sequence_plan` reports a plan that uses one of them.

---

## Getting started

1. Build the server:

   ```bat
   dotnet build TestStandMCP.csproj -p:Platform=x64
   ```

   It is written to `bin\x64\Debug\net8.0-windows\TestStandMCP.exe`. Keep that folder together: the TestStand
   rules for the agent are in its `skills` folder.

2. Start it from your host app. This example (C#, `Microsoft.Copilot.SDK` 2.0.16) gives the agent the TestStand
   tools and rules, and asks before every call that is not read-only:

   ```csharp
   using Microsoft.Copilot;
   using Microsoft.Copilot.Rpc;
   #pragma warning disable MCPSDK001 // PermissionDecision is marked experimental

   var server = @"C:\Tools\teststand-mcp\TestStandMCP.exe";
   var skills = Path.Combine(Path.GetDirectoryName(server)!, "skills");
   await using var client = new CopilotClient(new CopilotClientOptions { Mode = CopilotClientMode.CodingAgent });
   await client.StartAsync();
   await using var session = await client.CreateSessionAsync(new CreateSessionOptions
   {
       // The TestStand tools, and what reads the TestStand rules. A shell would let the model work around the prompts.
       Tools = new() { AvailableTools = ["mcp:*", "builtin:skill", "builtin:view"] },
       Skills = new() { Directories = [skills] },
       Mcp = new()
       {
           Servers = new Dictionary<string, McpServerConfig>
           {
               ["teststand"] = new McpStdioServerConfig
               {
                   Command = server,
                   Args = ["--Server:Console=false"],
                   Timeout = 600_000, // milliseconds; an import or an analysis can take minutes. See "Long tests" below
               },
           },
       },
       Permissions = new()
       {
           OnRequest = (request, _) => Task.FromResult(request switch
           {
               PermissionRequestMcp { ReadOnly: true } => PermissionDecision.ApproveOnce(),
               PermissionRequestMcp call when Confirm($"{call.ToolName} {call.Args}") => PermissionDecision.ApproveOnce(),
               PermissionRequestRead read when Path.GetFullPath(read.Path).StartsWith(skills + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                   => PermissionDecision.ApproveOnce(),
               _ => PermissionDecision.Reject("The user did not allow this."),
           }),
       },
   });

   static bool Confirm(string call)
   {
       Console.Write($"Allow {call}? [y/N] ");
       return Console.ReadLine() == "y";
   }

   await session.SendAndWaitAsync("Open C:\\Product\\Sequences\\Main.seq and list its steps.", TimeSpan.FromMinutes(10));
   ```

   `run_tool` can run any tool, so show its arguments when you ask: they name the tool that will really run.

3. Ask for something: *"Open C:\Product\Sequences\Main.seq and list its steps."* The agent connects to TestStand
   by itself.

[`Test/CopilotHost`](Test/CopilotHost/README.md) is a small host that lists the tools and measures how well a
model picks them. It needs no TestStand.

---

## The tool gateway

| Tool | Does | Asks for permission |
|---|---|---|
| 14 everyday tools | connect, open, create, save, read steps, insert steps, run, read results | the ones that change or load something |
| `find_tools` | finds hidden tools by a description of the task | no |
| `describe_tool` | returns one tool's arguments | no |
| `read_tool` | runs a hidden tool that only reads | no |
| `run_tool` | runs any hidden tool | yes |

**Reading files.** Loading a sequence file can run code in it. `read_tool` and the read-only everyday tools
therefore only read a file while the server has it open, or a file below a folder in `Gateway:ReadFolders`.
Opening a file asks for permission; once it is closed, reading it needs permission again.

**Starting TestStand.** The first call that needs TestStand starts it, and that can be a read-only call that asks
for nothing. It then uses the [environment](#teststand-environments-tsenv) from the settings.

**Stopping.** When your app cancels a call that still waits, it is dropped. Cancelling a running `run_sequence`
terminates the execution: its Cleanup steps still run, and the next call waits up to 30 seconds for them. While
`run_sequence` or `start_execution` still loads the file, a cancel means that nothing starts. Every other running
tool goes on to its end, and an execution from `start_execution` goes on until `terminate_execution`.

**Long tests.** An app can also cancel a call because it took longer than its `Timeout`, and for `run_sequence` that
ends the test. Run a test that can take longer with `start_execution`, and get its result with `wait_for_execution`:
cancelling that one leaves the test running.

**Closing your app.** End the running tests first, and give their Cleanup steps time to finish. When its input is
closed, the server terminates every test that still runs, gives the Cleanup steps 30 seconds, aborts what is left, and
ends. But an MCP client library may kill the server after 2 or 3 seconds, and then the rest of the Cleanup steps
never runs.

### Settings

Set them in the `appsettings.json` **next to the executable**, or as an argument such as `--Server:Console=false`.

| Setting | Default | Meaning |
|---|---|---|
| `Gateway:Mode` | `gateway` | `full` lists all 256 tools |
| `Gateway:ReadFolders` | empty | folders, on a drive or a network share, whose `.seq` files may be read without a prompt |
| `Gateway:EverydayTools`, `Gateway:ExcludedTools` | built in | replace the lists in `src/Tools/ToolGateway.cs`; `[]` is an empty list |
| `Server:Console` | `true` | `false` = no console window; the log goes to the host's stderr |

---

## Without an MCP server: the command line (CLI)

If your client cannot run MCP servers but your agent can run shell commands, or for scripts and CI jobs,
the same executable runs every tool directly, with the same answers:

```powershell
TestStandMCP.exe --tools "numeric limit"                     # find a tool
TestStandMCP.exe --describe-tool get_numeric_limits          # its arguments
TestStandMCP.exe --call get_numeric_limits --args args.json  # run it; args.json holds one JSON object
```

`export` writes the JSON models of whole folders. With `--state`, the next run skips unchanged files:

```powershell
TestStandMCP.exe export C:\Product\Sequences --out C:\Models --state C:\Models\state.json
```

**[The command-line guide](docs/cli-mode.md)** covers the options, the exit codes, several calls in one
process and the text to give your agent. **[A complete example](docs/examples/cli-example.ps1)** builds,
runs, exports and rebuilds a small sequence.

It can do nearly everything the server can. So if MCP servers are blocked by policy, ask whether this is
allowed too, and do not allow-list `--call`: that would also allow the tools that overwrite files and run
sequences.

---

## Key Features

### Engine & Station
- Connect / disconnect from the TestStand engine
- Read station info, globals, options, and process model
- Validate expressions and expand path macros
- Connect against an alternate **TestStand environment** (`.tsenv`) — see below

### Sequence File Management
- Open, create, save, and close `.seq` files
- Read and write file-level metadata and globals
- Choose the on-disk format per file — compressed `binary`, `xml` (git-diffable) or `ini`

### Whole-File Rebuild & Verification
- **Export / import a complete sequence file** (`export_sequence_file`, `import_sequence_file`) —
  writes the whole file as a JSON model and rebuilds it elsewhere: types with their attach state,
  file globals, every sequence with parameters/locals, and all steps with their full module
  configuration. This is the way to migrate, clone or bulk-edit a file; the granular tools are for
  surgical single edits
- **Native diff** (`diff_sequence_files`) — the same FileDiffer the Sequence Editor uses, with
  category/path/change-type filters and grouping
- **Verification tools** — `validate_sequence_plan` (checks a planned step list *before* building:
  unclosed blocks, undeclared variables, forbidden `Goto`/`Label`), `audit_sequence_references`
  (undeclared `Locals.`/`Parameters.`/`FileGlobals.` references in the built sequence) and
  `audit_type_consistency` (duplicate or mismatched type registrations — which a content diff
  cannot see)
- Clone a single sequence within a file or across files (`duplicate_sequence`), plus type
  definitions, file globals and file attributes

### Sequence Editing
- Insert, rename, duplicate, and delete sequences
- Insert, move, rename, delete, and enable/disable steps
- Set step expressions, preconditions, pass/fail actions, and loop settings
- Configure `MessagePopup`, `PropertyLoader`, `NumericLimitTest`, and `StringValueTest` steps
- Manage local variables, sequence parameters, and file globals — including typed, nested and
  array members, numeric representation/format and property flags
- Create and edit **enumeration data types** (`create_enum`, `add_enum_value`, `rename_enum_value`,
  `set_enum_values`, …) stored in the sequence file
- Full undo/redo support (including grouped undo transactions)

### Execution Control
- Start executions with any entry point (`Single Pass`, `Test UUTs`, custom sequences)
- Poll status, wait for completion, and retrieve structured results
- Break, resume, abort, restart, and terminate executions
- Step over / into / out at both execution and thread level
- Set and list breakpoints; monitor watch expressions
- **Live thread-context inspection** — read and write a running or paused thread's *runtime* state
  (`inspect_thread_context`, `evaluate_in_thread_context`, `get_runtime_variable`,
  `set_runtime_variable`, `get_runstate_summary`): live variable values, the execution cursor, and
  "Set Next Step" — a scope the ordinary expression tools cannot reach

### Adapters & Step Types
- Load/unload adapters (LabVIEW, CVI, .NET)
- Inspect adapter details and module parameters
- List step types from loaded type palettes
- **Typed code-module configuration** — dedicated tools to configure a step's module per adapter
  (`configure_dotnet_module`, `configure_dll_module`, `configure_labview_module`,
  `configure_sequence_call_module`); the step's adapter is switched
  automatically when needed, and the code module's parameter interface is loaded afterwards
  (the editor's "Load Prototype")
- Every module setting is **verified by reading it back**, so the result reports only what really
  landed on the step — a target that could not be resolved is named instead of silently accepted

### Reporting & Results
- Generate HTML/XML/TXT reports for completed executions
- Save reports to disk or retrieve full report text
- Export results using configured result schemas

### Synchronization Objects
- Create and manage Semaphores, Mutexes, Queues, Notifications, and Rendezvous objects

### Sequence Editor GUI
- Launch and close the TestStand Sequence Editor
- Open sequence files in the editor for visual inspection
- Start executions directly from the editor GUI

### Search & Analysis
- Search steps by name, type, expression, or comment
- **Native find / replace** (`find_in_file`, `replace_in_file`) using the TestStand search engine —
  regex, whole-word and case options; replace operates on string-valued properties
- Run the NI Sequence Analyzer and return messages sorted by severity
- **Detailed analysis** (`analyze_sequence_file`) — typed messages with severity counts and a
  minimum-severity filter. Pass `async: true` and poll `get_analysis_status` for large files: the
  analyzer loads every step's code module, so a run can take minutes and exceed the MCP request
  window. A run that produces zero messages is reported as `resultSuspect` rather than "clean"

### User & Privilege Management
- List users and read the currently logged-in user
- Create and delete users, set passwords, check whether a login name exists
- List a user's enabled privileges and test a specific privilege

### Output & UI Messages
- Post, list, and clear engine output messages (visible in the editor's Output pane)
- Post UI messages to a running execution's thread (for custom operator interfaces)

### Station Configuration & Data
- Manage engine **search directories** (list, add, remove)
- Edit **custom data types** — add, list, and remove fields
- Read and write CSV files via the TestStand **CSV record streams**
- Create result-log helpers, batch-sync objects, and set up interactive step execution
  (model/execution-bound features; availability depends on engine context)

---

## TestStand Environments (`.tsenv`)

A station that hosts several products usually isolates each one's TestStand `CommonAppData`,
`Public` and `LocalAppData` directories in a separate **environment**. The Sequence Editor selects
one with its `/env <path.tsenv>` command-line switch; this server does the same thing in-process.

By default nothing changes: without an environment the server connects to the **global** one exactly
as before.

### Configuring it

The environment is applied when the engine is created and is then **fixed for the life of the server
process**, so it is a property of the server, not of a call. Configure it where the server is
defined and restart the server to change it.

**The recommended way: pass it where your host app starts the server**, so it holds no matter which tool
runs first:

```csharp
Args = ["--Server:Console=false", @"--TestStand:EnvironmentPath=C:\MyProduct\Config\MyProduct.tsenv"],
```

An environment variable does the same job. Note the double underscore, which is how .NET maps a nested key:

```csharp
Env = new Dictionary<string, string> { ["TESTSTAND_MCP_TestStand__EnvironmentPath"] = @"C:\MyProduct\Config\MyProduct.tsenv" },
```

**Or in `appsettings.json`** — the one **next to the executable**, which is the only one that is
read. The copy in the repository root is just the source; the build deploys it to the output
directory, so edit the source and rebuild rather than the deployed copy:

```jsonc
"TestStand": {
  "EnvironmentPath": "C:\\MyProduct\\Config\\MyProduct.tsenv",
  "EnvironmentAutoDetect": false,
  "ConnectTimeoutSeconds": 120
}
```

**Or per call** — useful for a one-off, but see the warning below:

```
connect_engine(tsenv_path: "C:\\MyProduct\\Config\\MyProduct.tsenv")
connect_engine(tsenv_path: "auto", tsenv_search_from: "C:\\MyProduct\\Components\\Sequences\\Main.seq")
```

> **`connect_engine(tsenv_path: …)` has to be the first engine call of the session.** Any other tool
> before it connects the engine implicitly — to the *global* environment — and the environment can no
> longer be changed afterwards; you then get an error telling you to restart the server. The config
> routes above have no such ordering requirement, which is why they are the recommended ones.

**Precedence**, highest first: the `connect_engine` argument → `--TestStand:EnvironmentPath=…` on the
command line → the `TESTSTAND_MCP_…` environment variable → `appsettings.json`. `EnvironmentAutoDetect`
and `ConnectTimeoutSeconds` have no tool parameter; they come from the three configuration channels
only, in the same order.

New parameters need a **fresh MCP session**: clients cache the tool catalog when the session starts,
so `tsenv_path` and `tsenv_search_from` only appear after reconnecting the server.

### How `auto` finds the file

`auto` walks up from the given `.seq` (or directory) and checks every ancestor **both in itself and
in its immediate subdirectories** — so the common layout

```
C:\Product\Config\Product.tsenv            <- the environment
C:\Product\Components\Sequences\Main.seq   <- the sequence files
```

resolves at `C:\Product`, even though `Config` is a *sibling* of the walked path and never an
ancestor of it. The scan is one level deep, the directory itself wins over its subdirectories, and
several `.tsenv` files at the same ancestor are reported as **ambiguous** rather than guessed. For a
layout this does not cover, name the file with `tsenv_path` instead.

Setting `EnvironmentAutoDetect: true` applies the same search to the first sequence file opened, so
callers need not pass anything — it is off by default because it pins the environment implicitly,
from a file path.

### Three things worth knowing

- **The environment is fixed for the life of the server process.** TestStand only accepts it before
  the engine is created, so `connect_engine` with a *different* `tsenv_path` is an error — restart
  the server to switch. A lazy reconnect after a server restart keeps the environment it had.
- **It is verified, not assumed.** After connecting, the engine is asked what it actually did
  (`GetEnvironmentPath`, plus the effective roots compared against their global counterparts). If the
  redirect did not take, the connect fails instead of silently working against the wrong
  `CommonAppData`. `get_engine_paths` reports `environmentPath`, `environmentActive` and the three
  effective directories.
- **A bad environment fails loudly and early.** A `.tsenv` whose `CommonAppData` TestStand has never
  initialized (no `Cfg\GeneralEngine.cfg`) makes the engine raise an interactive dialog no headless
  caller can answer. The file is validated up front, TestStand's own `CanInitializeEngine()` is asked
  before the engine is constructed, and the connect itself is bounded by `ConnectTimeoutSeconds` — so
  a misconfiguration returns an error naming the defect instead of hanging the session.

### It reaches the child processes too

Several tools do their work in a separate process that starts an engine **of its own**, so an
environment applied only in-process would leave them on the global station configuration — silently,
with no error to notice. All of them now receive it:

| Tool | Child process | How |
|---|---|---|
| `analyze_sequence_file`, `run_sequence_analyzer` | `AnalyzerApp.exe` | `/env` |
| `diff_sequence_files`, `compare_sequence_files` | `FileDiffer.exe` | `/env` |
| `launch_sequence_editor`, `open_file_in_editor`, `run_in_editor` | `SeqEdit.exe` | `/env` |
| `load_module_prototype` (isolated worker) | this server, re-launched | `--tsenv` |

Only the environment the engine **verified itself into** is forwarded, so a child can never be sent a
path the parent did not prove. Without an environment the command lines are byte-identical to what
they were before.

Two limits worth knowing. The prototype worker is dispatched before any configuration is built, so
the explicit argument is the *only* channel that reaches it — `appsettings.json` and the inherited
`TESTSTAND_MCP_…` variables do not. And `SeqEdit.exe` is single-instance: if an editor is already
running, your file opens in *that* instance and keeps the environment it was started with, which
`/env` cannot change — the server logs a warning instead of implying a match.

`open_sequence_file` additionally warns when a file belongs to a *different* environment than the one
the engine runs in. The file still opens; the warning exists because its process models, type
palettes and station globals resolve from another `CommonAppData`.

---

## Useful CLI Flags

```bat
TestStandMCP.exe --help          # All commands, including export and --call (see "command line" above)
TestStandMCP.exe --version       # Print version and exit
TestStandMCP.exe --list-tools    # Print all registered tool names and descriptions
```

---

## Notes

- The server communicates over **stdin/stdout** using the MCP JSON-RPC protocol. Do not write anything else to stdout in a custom build.
- Logging is written to **stderr** and is shown in a console window of its own, unless `Server:Console` is `false`.
- Always call `save_sequence_file` after editing a sequence to persist changes to disk.
- Use `NI_Flow_If / NI_Flow_Else / NI_Flow_End` for conditional branching — never `Goto/Label`.
- A `.seq` is written as compressed **binary** by default (`TOF1` magic, not text-searchable). Pass
  `file_format: "xml"` to `create_sequence_file` / `save_sequence_file` for a human-readable, git-diffable
  file; `get_file_properties` reports the current format, and `import_sequence_file` reproduces the
  exported file's format automatically.

---

## Build

The bitness must match TestStand. A build is 64-bit unless you ask for `-p:Platform=x86`:

```bat
dotnet build TestStandMCP.csproj -p:Platform=x64
```

The executable is `bin\x64\Debug\net8.0-windows\TestStandMCP.exe`. To rebuild, stop a running server first,
because it locks the file:

```bat
taskkill /F /IM TestStandMCP.exe
```

The code is compiled against the API of TestStand 2023, so a tool that uses something newer than your TestStand
fails when it is called. To see all of these at once, compile against the installed version; every error names
something it lacks:

```bat
dotnet build TestStandMCP.csproj -p:Platform=x64 "-p:TestStandInterop=C:\Program Files\National Instruments\TestStand 2017\API\DotNET\Assemblies\CurrentVersion"
```

This does not cover calls that are only resolved at run time (`dynamic` in the code). Afterwards, build again
without the option.

Run the integration tests (they drive a real TestStand engine, so TestStand must be installed):

```bat
dotnet test Test\TestExecution\TestStandMCP.IntegrationTests.csproj -p:Platform=x64
```

---

## License

See the `LICENSE` file in this repository.