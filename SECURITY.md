# Security policy

## Reporting a vulnerability

Please report security problems privately through GitHub: on this repository, open **Security → Report a vulnerability**. Do not open a public issue or pull request for a vulnerability.

Include what you found, how to reproduce it, the Harness release (`sudo harness status`), and what an attacker could achieve. You will get an acknowledgement, and the fix will be coordinated with you before any details are published. Reporters are credited unless they prefer not to be.

## Supported versions

Fixes go into the next release, which `sudo harness upgrade` installs. Run the latest `stable` release.

## Scope

Harness is designed for a network you control: see the [deployment boundary](docs/setup.md#deployment-boundary) and the [trust boundaries](docs/architecture.md#trust-boundaries). In particular:

- **In scope:** one account reaching another account's data or commands; an agent's commands escaping their owner Pod's confinement, network policy or admission policy; bypassing authentication, session or antiforgery checks; reaching the API without going through the web proxy; the companion's enrollment, certificates or protocol; secrets leaking into logs, transcripts or responses.
- **Out of scope:** attacks that require being an Administrator or operating the machine (both are trusted); exposing Harness to the Internet against the guidance; the behavior of the models you connect, including prompt injection that stays within an agent's own sandbox and permissions.
