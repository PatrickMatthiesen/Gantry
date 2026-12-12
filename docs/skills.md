# Agent skills

Gantry includes two skills for working with a Gantry solution in Codex.

- Assess and migrate Ansible projects with [ansible-to-gantry](../skills/ansible-to-gantry/SKILL.md).
- Write offline tests for Gantry pipelines with [gantry-testing](../skills/gantry-testing/SKILL.md).

Use `--skills` when creating a solution.

```sh
gantry init homelab --skills
```

Run this command inside an existing solution.

```sh
gantry add skills
```

When creating a solution, you can combine `--skills` with `--template` on `gantry init`. For an existing solution, install templates with `gantry add template`. From another directory, use `gantry add skills --solution <path>` to install the skills.

The standalone binary and .NET tool embed both skills and their references. Installation works offline and writes the files to `.agents/skills/` in the solution root. Commit that directory if you want to share the skills with your team.

Gantry keeps identical copies and installs missing files. If a bundled file differs from an existing copy, or if its destination uses a symbolic link, the command stops before it writes any files. Move the conflicting file or directory before retrying. `gantry init --force` leaves skill file protections in effect.
