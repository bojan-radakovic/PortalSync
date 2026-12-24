---
name: check
description: Run every check of PortalSync in one go - code style, lint, vulnerable packages, build with warnings as errors, and all unit and integration tests. Use when asked to run the tests, lint, check code style or verify the project, and before every commit, push or pull request.
---

# Check the project

Run from the repository root:

```bash
scripts/check.sh
```

It needs only Docker. It works on a copy of the repository and starts its own PostgreSQL and
RabbitMQ, so it does not touch the Compose services or their data. A run takes about
three minutes; the first one also downloads the images.

| Line | What it covers |
| --- | --- |
| `docker-compose.yml` | The Compose file is valid |
| `style, lint and vulnerable packages` | `dotnet format` with `.editorconfig`, known vulnerable NuGet packages |
| `build and tests: <group>` | Release build with warnings as errors, then one group of the tests. The groups are in `scripts/test.sh` and together cover every test except the E2E tests |
| `whole system in Docker Compose` | Builds the images, starts everything as `docker compose up` does, and runs the E2E tests (`scripts/e2e.sh`) |

## When something fails

- **Style**: run `scripts/check.sh --fix`. It changes files in the repository, so look at
  `git diff` afterwards. Do not run it with someone else's uncommitted work in the tree unless
  they agree.
- **Build or test**: read the full log named in the output and fix the cause. Never make a check
  pass by deleting or skipping a test, or by lowering a rule in `.editorconfig`.
- **Vulnerable package**: tell the user which package and version. Ask before changing it.
- **Exit code 2**: nothing was checked, usually because Docker is not running. Say so.

## Report

Say which lines passed and which failed, with the test counts. Do not say the checks passed
unless the script exited with 0.
