# Roslyn C# for Vice

C# code questions answered by the compiler (Roslyn), for the AI agents you run in Vice. Agents get
precise answers in a few hundred tokens instead of grepping and reading whole files.

| Tool | What it answers |
| --- | --- |
| `roslyn_find` | Where is this type / member? (name, `Type.Member`, CamelCase humps) |
| `roslyn_info` | What is it: signature, summary, members, who uses it, what it uses. Also for outside types (BCL, NuGet, Unity): which assembly and version each project gets it from |
| `roslyn_body` | The source of one member, with line numbers |
| `roslyn_refs` | Every reference, told apart: call, read, write, create, type use, override; and what is done with the value: result ignored, discarded (`_ =`), tested in a condition, assigned, returned, passed on (`use: "ignored"` lists only the unchecked ones) |
| `roslyn_calls` | Call hierarchy in or out, as a tree, interface dispatch included |
| `roslyn_fence` | The code around a topic: what is inside, what touches it, where shared code stops it, and the static state it shares with other code. Start it from an Agent Memory Graph node (`node`) to see which of the node's symbols the fence holds and which inside files the node never names. `full` writes every row to a file. Save a fence and check later whether the topic grew |
| `roslyn_impact` | What a change reaches, and the tests to run (a `dotnet test --filter`, or the Unity Test Runner filter). Follows command dispatch too: when a `switch` on a command kind picks the changed handler, the tests that build that kind of command are named |
| `roslyn_diagnostics` | Compiler and analyzer errors of a file, a project, or your uncommitted files |
| `roslyn_rename` | A compiler-checked rename: preview first, apply writes every file |
| `roslyn_outline` | The map of a file or a type: members with line, modifiers, attributes, size, branches, use count |
| `roslyn_hierarchy` | Bases up (including outside ones like `MonoBehaviour`) and every derived type / implementation / override down |
| `roslyn_unused` | Dead code by compiler references; fields written but never read. Unity aware: messages, serialized fields and Inspector-callable methods are listed apart |
| `roslyn_hotspots` | Most branches, longest members, most depended on, biggest types, and files that are both complex and often changed (git) |
| `roslyn_hotpaths` | What runs every frame (Unity `Update`, `LateUpdate`, `FixedUpdate`, `OnGUI`, or your own tick) and what costs in it: allocations, LINQ, string building, closures, `GetComponent` / `Find` / `Camera.main`, logging; each with its call chain. One-time lazy creation (`if (x == null)`, `??=`) is left out |
| `roslyn_rules` | Your architecture rules ("the simulation must not use `UnityEngine`", "no `float` in deterministic code"), kept in `vice-roslyn/rules.json` in the code base. `try` checks a rule without saving it |
| `roslyn_deps` | What a part of the code (projects, folders, namespaces, types) uses outside itself, or who uses it, grouped by namespace / project / folder / type. Read-only |
| `roslyn_diff` | What changed since a commit or branch, member by member (not formatting or comments), what it reaches and which tests to run |
| `roslyn_status` | How the code base was loaded: each project with its project file and the .NET it compiles against, Unity copies, load errors, index time and version, pending edits |

The eighteen tools cost about 3,500 tokens of tool definitions. Switch single tools off in Agent
Tools if you need fewer.

## The tab

- **Map**: projects, then the folders of a project, then the types of a folder, as a graph; lines are
  uses (thicker = more), dashed lines inheritance. Hover to light up a node's links. Click a type
  for its details; double-click (or **Around it**) for its neighborhood: what uses it on the left,
  what it uses on the right, bases above, implementations below. Walk the code by double-clicking.
- **Details** (right): signature, summary, where it is, and tabs for its members (size and branches
  as bars), source (with line numbers), references, calls, hierarchy and impact.
- **Health**: hotspots, per-frame cost, unused code, rules (edit them here) and changes since a
  commit. Every row opens the symbol; a per-frame finding opens the source at its line.
- **Fences**: draw a topic from its entry points and see it as border in → inside → border out.

## How it works

- A small .NET service (in `server/`) loads your solutions with MSBuild, the way the compiler sees
  them, and keeps an index of symbols and their uses. It is built on your machine on first use.
- **Unity projects:** the Unity `.csproj` files are often stale, so the file lists come from the
  `.asmdef` / `.asmref` folders. Code that exists twice (a shared folder that both the game and
  Unity compile) is read once. When the two copies compile against different .NET libraries (a
  net10 library and Unity's netstandard copy of it), the Unity copy is kept for the Unity
  assemblies that use it, so they are checked against Unity's own BCL; its symbols still come from
  the one indexed copy (`roslyn_status` shows these copies). The Unity copy takes its file list from
  the library's own project, since Unity's csproj lags behind new and deleted files.
- **Unity settings, as Unity compiles:** local packages (`file:` paths outside `Assets`) get their
  files from their `.asmdef` folder too, and a repository's `Directory.Build.props` (for example
  `TreatWarningsAsErrors` meant for its SDK projects) does not turn Unity's warnings into errors.
- The first load of a code base reads everything (a large game: about a minute). The index is
  saved: later loads re-read only the files that changed (about a second).
- Files are watched while the service runs. An answer waits for the files saved just before the
  question, so it never comes from the code before your own edit.
- Names are never guessed: an ambiguous name returns the candidates with their ids, and an unknown
  name says so. Nothing falls back to text search.

## Cost on your machine

- The service starts on first use, not with Vice, and stops after 20 minutes without use.
- At most 2 code bases are loaded at once (settings).
- Compilations (needed for bodies, diagnostics and rename) are dropped after 90 s without queries;
  the index keeps answering. Idle CPU is zero; the UI does not poll.

## Requirements

- Vice 0.2.0 or newer, with the Agent Tools module.
- The .NET 10 SDK (`dotnet --list-sdks`). Roslyn's MSBuild loader ships for .NET 10 only.

## Develop

```
npm test        # end-to-end tests on a small fixture solution, and backend tests
```

Load the folder in Vice with Modules → Add local module.
