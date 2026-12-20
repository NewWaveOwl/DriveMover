# DriveMover engineering rules

- Build DriveMover locally first. The application must not require a DriveMover account, hosted service, or telemetry.
- Use .NET 10 LTS, C#, Avalonia/XAML and MVVM. Keep Domain independent of the UI, provider services and OS APIs. Application defines use cases and transfer contracts; Infrastructure and engine projects implement them. Desktop and CLI are entry points.
- Keep provider-specific behavior inside an adapter. Route zero-local-file-copy requests only to a compatible direct remote engine. Native mounted drives can cache data. Never silently stage file contents on disk or switch engines.
- Default to copy. Preserve source data, protect existing destination files, verify before declaring success, and require separate confirmation and verified destination availability for source deletion.
- Treat cloud credentials and content as private. Never include real accounts, OAuth secrets, config files, filenames or user data from personal migrations in code, tests, logs, issues, or screenshots. Tests must use synthetic data.
- Use bounded buffers and cancellation, report unsupported entries and transfer failures, handle retries without duplicating confirmed files, and distinguish transferred bytes from verified files.
- Use named branches such as `feat/12-file-filters` or `fix/7-copy-conflicts`. Link issues, keep PRs focused, include verification and UI evidence when applicable, and use CI before merging to main.
- Follow the Figma Command Center layout and Guided Migration light theme. Use the shared design tokens and Oxygen Mono; keep example data explicitly labeled.
- Before submitting, run `dotnet build DriveMover.sln` and `dotnet test DriveMover.sln`. Document any checks that cannot run.
- Update relevant project-board issues when implementation status or acceptance evidence changes. A feature is complete when implemented, verified, documented where necessary and merged.
