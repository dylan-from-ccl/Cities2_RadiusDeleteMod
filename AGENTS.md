# Repository Development Guidelines

These guidelines apply to every change in this repository.

## Code quality

- Comment non-obvious game lifecycle, ECS safety, job dependency, and UI integration decisions heavily. Comments should explain why a constraint exists, not restate syntax.
- Keep changes focused and preserve the existing public behavior unless a compatibility or safety fix requires otherwise.
- Do not include references to automated code-generation tools or assistants in source code, branch names, commit messages, release notes, or other user-facing material.

## Research and compatibility

- Research relevant Cities: Skylines II release notes and inspect the current game assemblies before changing game-facing behavior.
- Treat the installed Cities: Skylines II modding toolkit and managed assemblies as the compatibility source of truth.
- Prefer supported game lifecycle APIs over direct ECS structural changes, especially for deletion, ownership, networks, and tool definitions.

## Safety and performance

- Perform a security and destructive-operation audit for every feature that changes game state. Validate UI inputs and reject invalid, protected, temporary, or already-deleted entities.
- Perform an optimization and efficiency audit for hot paths. Check allocations, duplicate work, forced job completion, command-buffer playback, and dense-map behavior.
- Never assume that an entity remains valid between selection and deferred command-buffer playback.

## Validation

- Build the UI from the lockfile and run the production dependency audit.
- Build Release configurations with the installed Cities: Skylines II toolkit and verify mod postprocessing.
- Test destructive changes in an isolated playset and inspect game logs after each scenario.

## Git workflow

- Create focused commits with detailed descriptions.
- Push each completed commit to the active branch on the fork immediately after it is created.
- Never push changes to the upstream project unless the repository owner explicitly requests it.
