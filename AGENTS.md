# AeroDB.SurrealDb.EfCore Project Guidelines

## GitHub Flow and development sync

- Follow [GitHub Flow](https://docs.github.com/en/get-started/using-github/github-flow)
  with `main` as the integration branch. Use a short-lived topic
  branch for a focused change, test it, review the PR and retire the branch
  after merge. Publish NuGet packages only from reviewed version tags on
  `main` (for example, `v1.2.3` or `v1.2.3-rc.1`). Preserve existing work
  and follow the repository's authorization requirements for each Git action.
- At the start of work and before integration testing or handoff, check the
  current branch against its same-named upstream on `origin`. Report any
  unpublished commits. Integrating a different branch is a separate operation.
- When consumed from ContractorAI, use its root `scripts/Sync-Submodules.ps1`
  with `-Module` and `-RequireCurrent` to verify active paths. With sync
  approval, add `-Apply` to update and rerun affected tests. Fast-forward
  clean branches only. Report local work, diverged history, detached HEAD
  or missing tracking without stashing, resetting or switching branches.
- Leave third-party repositories and forks alone. Do not change parent
  gitlinks, create commits or push without separate authorization. CI and
  releases use the recorded revisions. Respect `Directory.Packages.props`
  wherever central NuGet package management is enabled.

## Submodule ownership and third-party bug fixes

- Verify the original project's ownership before changing a submodule. A fork
  hosted under `microbian-systems` does not make its third-party upstream code
  ours. For example, `surrealdb.net`, Wolverine, and Marten are third-party
  projects even when checked out from our forks.
- Do not modify third-party submodule code for application features,
  convenience, speculative refactoring, or upgrades. Read-only inspection is
  permitted.
- The only exception is an explicitly approved, legitimate upstream bug fix:
  reproduce the defect with a failing regression test, verify we are working
  in a fork of the original repository, make the smallest correction, and
  verify the regression and relevant existing tests pass. Document the issue,
  fix, and evidence, and plan to submit a PR to the original upstream project.
- If ownership, the bug, or fork provenance is uncertain, stop and ask. Do not
  create a fork or submit a PR without the user's explicit authorization.
- Owned submodules also require explicit permission for the specific change.
  Bug-fix approval does not authorize unrelated edits, branch/remote changes,
  checked-out commit or parent submodule-pointer changes, `.gitmodules` edits,
  commits, pushes, publication, or adoption into the application.


## Tech Stack
- **Backend framework**: .net core (.net 10+)
- **Service Layer**: Orleans - main services layer
- **Data persistence**: MartenDB, Postgres
- **ORM**: Entityframework Core (SurrealDB)
- Scalar for API
- **Patterns**:
    - HTMX.NET for server-side interactivity.
- Open Telemetry using serilog and openobserve (serilog sinkg for openobserve)

## Frontend
- Prefer Blazor/Razor over JS libs/frameworks
- If creating Razor/Blazor/Cshtml files - always prefer code behinds instead of inline code
- **Language**: TypeScript first (using `Microsoft.Typescript.MSBuild` for compilation).
- **Strategy**: Using CDN first.
- **CSS Framework**: Tailwind CSS
- **UI Components**: Radzen Blazor
    - HTML/Markdown editor: radzen wysiwyg editor
    - Markdig for markdown rendering
- **JS Libraries**:
    - htmx
    - alpinejs
    - preact

## Coding / Architectural Patterns
- Use GoF patterns and SOLID
    - Make use of Decorator, Visitor, Strategy, Observer and Factories abundantly but only where it makes sense to doo so
- Make use of DDD "lite" 
    - We don't need to go all in but use the basics and foundations to help with clean architecture


## Testing
- **Unit Testing**: TUnit
- **GUI Integration Testing**: Microsoft Playwright
- Use Alba for any asp.net core integration testing
- Use nsubstitute, autofixture and fakeiteasy for mocking (mainly nsubstitute, fakeiteasy when beneficial)
- Use nuget pkg bogus for fake data
- **Assertions**: Use **Shouldly** for assertions. **Do NOT use FluentAssertions**.


## Git Submodules 
- `./wolverine` - third-party WolverineFX source; read-only by default.
- `./marten` - third-party MartenDB source; read-only by default.
- SurrealDB client and embedded engines use the official NuGet packages.
- Changes require the approved upstream bug-fix exception described above.

## Constraints & Rules
- use socratic method for guidance if something isn't clear
- DO NOT COMMIT Changes to git unless explicitly told to do so
- **DO NOT USE NPM**. All frontend dependencies should align with the CDN usage or libman`Microsoft.Typescript.Build` constraints.
- Testing Constraints
    - Do not use Moq
    - Do not use XUnit, NUnit, MSTest unless explicitly directed to do so
- Project includes a .NET MAUI hybrid web and mobile setup (newly created).
- All APIs should make use of minimal apis over mvc
- Avoid using Guids for primary keys, use Snowflake instead (where possible)
- Do not use newtonsoft.json (use system.text.json)
- all models to be saved to the database should make use of hte IEntity<long> or Entity (which inherits from IEntity<long>)
- FluentValidation is to be usd for validation of all models
- primary keys should be of type long unless explicitly needed otherwise.  The primary key can be generated using Snowflake.NewId()
- always use SOLID principles in the design of the code
- if something is unclear always refer to the ../docs documentation for clarity 
- take the socratic method and ask any architectural code decisions to me
- Avoid using reflection; prefer source generators for code discovery and generation
- for sample images on web pages use: Pexels client (PexelsService) in the aero.services project namespace
- Follow existing project structure and naming conventions.
- Do not introduce unnecessary abstractions.
- Do not change unrelated logic.

## MCP Servers

- **SurrealDB MCP** — linked but requires agent session restart to activate. After reboot, use for SurrealDB schema exploration, SurrealQL syntax validation, and live query testing.
- **mslearn (Microsoft Learn)** — use for .NET / C# / ASP.NET Core / EF Core guidance and code samples. Prefer this over web search for Microsoft technology questions.
- **ctx7 (Context7)** — use for third-party library and framework documentation (SurrealDB, etc.). Resolves official docs and code snippets.

## Important Docs

Agents should read relevant docs before generating code.

- `.docs/design/` — architecture, ADRs, gap analyses, research notes
- `.docs/plan/` — implementation plans, todo lists, migration plans
- `.docs/spec/` — formal specs, feature matrices, API parity


## Skills

Use the module creation skill when creating a new Aero CMS module:


