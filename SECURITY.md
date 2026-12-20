# Security

DriveMover handles personal files and cloud authorization. Please use GitHub's private vulnerability reporting if it is available for this repository. Do not post credentials, personal filenames, tokens, account details, or exploit data in public issues.

Include the affected version, a description of the impact, and reproducible steps using synthetic data. Do not perform destructive testing against third-party accounts.

Native and direct-cloud transfers preserve source files by default and protect conflicting destination content. DriveMover uses a per-user Rclone configuration, restricted local IPC and a separate SQLite job database. OAuth tokens are excluded from job records, output and diagnostics. Credential storage and operating-system paging limitations are documented in [direct cloud and worker](docs/direct-cloud.md).
