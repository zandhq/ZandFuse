# Security

ZandFuse runs a background service with high rights and installs its own updates, so security reports come first.

Please report a problem privately through [GitHub's form](https://github.com/zandhq/ZandFuse/security/advisories/new), not as a public issue. Only the newest version gets fixes.

What protects you today:
- The service accepts orders only from the account that installed it, over a local pipe. It opens no network port.
- An update must come from this repository's releases and match the SHA-256 that GitHub publishes. It never starts without your click.
- Installers from version 1.2.0 on are built by GitHub from this source. `gh attestation verify ZandFuse-Setup.exe --repo zandhq/ZandFuse` proves it.

Known gap: the installer is not code-signed yet.