---
description: How work is tracked in this repository
applyTo: "**/*"
---

# Work Tracking

Progress is tracked in `Documentation~/target/CHECKLIST.md`, not in GitHub issues.
Read `AGENT_ONBOARDING.md~` before starting work.

- Work on a branch per task (`<phase>/<topic>`, e.g. `p1/schema-types`); use `git worktree` when several agents work in parallel.
- Each PR description lists the checklist item IDs it completes and the tests that prove each one.
- After merge, tick the items in CHECKLIST.md and append the PR number.
- Use GitHub issues only for bugs found in already-shipped behaviour; reference the related checklist item if there is one.
