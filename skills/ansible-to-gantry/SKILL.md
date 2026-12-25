---
name: ansible-to-gantry
description: Migrate Ansible inventories, playbooks, roles, and templates to Gantry pipelines. Use for conversion, gap assessment, or parity review of an existing migration.
---

# Ansible to Gantry

1. Start with static inspection. Identify the playbooks, inventories, environments, and entry points in scope. Trace roles, imports, defaults, vars, templates, handlers, files, collections, and `ansible.cfg`. Record dynamic behavior that needs evidence. Keep secret values, vault contents, and sensitive output out of source, logs, examples, and reports.
2. Record the effective hosts, variable types and winners, privilege, task order, change detection, handler flush points, and failure behavior. Preserve these per environment and host. Leave dynamic plugins, lookups, and includes unresolved until a trusted implementation or sanitized snapshot establishes their behavior.
3. Check commands and flags with the installed CLI's help outside the solution. Check API and schema support against the project's pinned Gantry dependencies. If available, `gantry modules` and `gantry docs <operation>` describe the CLI's bundled catalog. Use an operation that preserves the source behavior. Use a reviewed fallback for missing capabilities or record the gap and its effect on rollout.
4. Review source configuration, host and pipeline code, dependencies, and execution scope before invoking Ansible or running a Gantry host or tests. Begin verification offline with trusted code and fake data. Use `gantry show --details` to compare declarations with the source role. Add `--redact` before sharing command and inventory output. Mark non-dev environments `protected: true` where supported. Select the environment and targets explicitly for live runs. Get separate authorization for a live plan and a live apply. A live plan opens target sessions and can resolve secrets.
5. Deliver the conversion and a `path:line` mapping for the source behavior, with assumptions, unresolved items, and verification evidence. Distinguish static review, offline checks, in-memory tests, and live results.

- Use [inventory](references/inventory.md) for variable precedence, target selection, and secret references.
- Use [roles](references/roles.md) for task ordering, branches, handlers, privileges, and rescue.
- Use [templates](references/templates.md) for byte parity, staged validation, and secret-bearing files.
- Use [modules](references/modules.md) for host registration and custom reconciliation.
- Use [review, troubleshooting, and reporting](references/review.md) to verify and hand off the migration. The `gantry-testing` skill adds fixture examples when installed. This guide can be used on its own.
