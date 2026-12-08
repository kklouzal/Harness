# Contributing to Harness

Thank you for helping. Harness is a single, opinionated codebase, so a little context up front saves everyone time.

## Before you start

- **Bugs:** open an issue with what you did, what you expected, what happened, and the Harness release (`sudo harness status` shows it). Logs from `sudo harness logs server` help a lot. Remove anything private from them first.
- **Features:** open an issue to discuss the idea before writing a large change. Harness has strong views on ownership, isolation and durability (see [Architecture](docs/architecture.md)), and a short conversation first avoids wasted work.
- **Security problems:** do not open a public issue. Follow [SECURITY.md](SECURITY.md).

## Making a change

1. Set up the toolchain described in [Development](docs/development.md): .NET SDK 10.0.403 (pinned by `global.json`), Node.js 24 LTS, and Docker for the database-backed tests.
2. Keep each pull request to one coherent change. Match the existing style: plain names, small focused types, and comments that explain *why* rather than *what*.
3. Change behavior and its documentation together. The guides in [`docs/`](docs/) are the contract, so update the relevant one in the same pull request.
4. Add or update tests for behavior you change. Database tests run against an isolated test PostgreSQL, never a real deployment's database.
5. Run the gate before you push:

   ```bash
   node scripts/gates.mjs --db local --install     # everything: build, format, backend, web, adapters, deploy renders
   node scripts/gates.mjs --changed --install      # faster: only the checks your change can affect
   ```

6. Write commit messages that say what changed and why, in the imperative ("Fix …", "Add …").

## Pull requests

Describe the change, why it is needed, and how you verified it: which gate checks you ran, and anything you tested by hand. Screenshots help for UI changes. A maintainer reviews every pull request; changes to security boundaries (owner Pods, network or admission policy, authentication, the companion protocol) get extra scrutiny.

By contributing, you agree that your contributions are licensed under the [Apache License 2.0](LICENSE), as the rest of Harness is.
