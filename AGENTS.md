# Enhanced Reactors — NPC Awareness Addon

A C# addon for Barotrauma that makes NPCs respond to radiation hazards from Enhanced Reactors.

## Planning

Read and follow [docs/PLAN.md](docs/PLAN.md) before planning or implementing changes. Present the plan first and wait for the user's explicit go-ahead before implementation. If questions for the user arise at either stage, stop until all are answered.

## Project documentation and checks

English is the primary language for project documentation. Keep the Windows and Linux development workflows and package targets working.

- [README.md](README.md) introduces the addon and covers installation and contributor setup. Update it when those workflows change.
- [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md) explains how the addon is built and how it works in the game. Consult it before changing the code and update it when the addon's implementation or constraints change. Keep release and deployment internals in the maintainer guide.
- [docs/FEATURES.md](docs/FEATURES.md) describes gameplay rules and the reasons behind them.
- [docs/DEBUG.md](docs/DEBUG.md) covers debugging, manual testing, and installing local Debug builds after feature and bug-fix work.
- [docs/TEST.md](docs/TEST.md) describes test coverage and how contributors can reproduce checks without maintainer access. For release tooling, document how to run its local checks here, not how to publish a release.
- [docs/MAINTAINERS.md](docs/MAINTAINERS.md) covers repository settings, release builds and verification, and publishing to GitHub and Steam Workshop. Put maintainer-only instructions and release pipeline details here. Refer to secrets by name only.

Keep the relevant document current when behavior or tests change. Check documentation against the code and scenarios. Keep local paths and secrets out of Git, and verify behavior changes with the server scenarios. Update this file only when general rules or the documentation structure change.

When a required scenario fails before a merge into `main`, preserve its setup and pass criteria while investigating. If it exposes a defect in the change being merged, fix that change and rerun the original scenario. If you confirm a defect in the test itself, document the evidence and obtain separate approval for the scenario change before merging.

When adding a feature or changing AI behavior, extend diagnostics wherever the new decisions, outcomes or failure modes would otherwise be invisible. Before changing telemetry, read and follow [Extending diagnostics](docs/DEBUG.md#extending-diagnostics). Update the debug guide and verify the report against a server scenario.
