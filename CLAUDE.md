## Skill preferences
- For all new UI, pages or screens: use /frontend-design:frontend-design only.
  Do not use design:*, canvas-design or superpowers:brainstorming for these.

## Project hub (keep it current)
- docs/project/map.json is the project map: sections of past work by build number, open jobs, reference (Key Vault names only, never values).
- After every build: add the new build number to its section (or a new section), update the jobs, run `node tools/project-hub/build.mjs`,
  then republish artifacts/project-hub/index.html to David's private page, artifact slug 5bff155a-f74b-4faf-8006-1ce9731f8a09.
