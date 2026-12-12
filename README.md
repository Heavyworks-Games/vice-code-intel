# Code Intel for Vice

C# code questions answered by the compiler (Roslyn), for the AI agents you run in Vice. Agents get
precise answers in a few hundred tokens instead of grepping and reading whole files.

| Tool | What it answers |
| --- | --- |
| `code-intel_find` | Where is this type / member? (name, `Type.Member`, CamelCase humps) |
| `code-intel_info` | What is it: signature, summary, members, who uses it, what it uses |
| `code-intel_body` | The source of one member, with line numbers |
| `code-intel_refs` | Every reference, told apart: call, read, write, create, type use, override |
| `code-intel_calls` | Call hierarchy in or out, as a tree, interface dispatch included |
| `code-intel_fence` | The code around a topic: what is inside, what touches it, where shared code stops it. Save a fence and check later whether the topic grew |
| `code-intel_impact` | What a change reaches, and the tests to run (a `dotnet test --filter`, or the Unity Test Runner filter) |
| `code-intel_diagnostics` | Compiler and analyzer errors of a file, a project, or your uncommitted files |
| `code-intel_rename` | A compiler-checked rename: preview first, apply writes every file |

The nine tools cost about 1,800 tokens of tool definitions. Switch single tools off in Agent Tools
if you need fewer.

## How it works

- A small .NET service (in `server/`) loads your solutions with MSBuild, the way the compiler sees
  them, and keeps an index of symbols and their uses. It is built on your machine on first use.
- **Unity projects:** the Unity `.csproj` files are often stale, so the file lists come from the
  `.asmdef` / `.asmref` folders. Code that exists twice (a shared folder that both the game and
  Unity compile) is read once.
- The first load of a code base reads everything (a large game: about a minute). The index is
  saved: later loads re-read only the files that changed (about a second).
- Files are watched while the service runs; answers follow your edits.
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
