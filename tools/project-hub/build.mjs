// Builds the Paddockside project hub page from docs/project/map.json and the git history.
// Run from the repo root: node tools/project-hub/build.mjs
// Writes artifacts/project-hub/index.html (artifacts/ is not committed). Claude publishes it as the private project page.
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '..', '..');
const map = JSON.parse(readFileSync(join(root, 'docs', 'project', 'map.json'), 'utf8'));

// Build number = position in the first-parent history, the same as git rev-list --count HEAD at that commit.
const log = execFileSync('git', ['-C', root, 'log', '--first-parent', '--reverse', '--date=short', '--format=%h%x09%ad%x09%s'], { encoding: 'utf8' });
const builds = log.trim().split('\n').map((line, i) => {
  const [hash, date, ...rest] = line.split('\t');
  return { n: i + 1, hash, date, subject: rest.join('\t').replace(/\s+/g, ' ').trim() };
});

const placed = new Map();
const problems = [];
for (const s of map.sections) {
  for (const n of s.builds) {
    if (placed.has(n)) problems.push(`build ${n} is in both ${placed.get(n)} and ${s.id}`);
    if (n > builds.length) problems.push(`${s.id} lists build ${n}, which doesn't exist yet`);
    placed.set(n, s.id);
  }
  s.builds.sort((a, b) => a - b);
}
const unsorted = builds.filter(b => !placed.has(b.n)).map(b => b.n);
const sections = map.sections; // kept in the order agreed with David

const now = new Date();
const generated = `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
const data = { ...map, sections, builds, unsorted, generated };
delete data.about;

const json = JSON.stringify(data).replace(/</g, '\\u003c');
const html = readFileSync(join(here, 'template.html'), 'utf8').replace('/*DATA*/', () => json);
const out = join(root, 'artifacts', 'project-hub', 'index.html');
mkdirSync(dirname(out), { recursive: true });
writeFileSync(out, html);

console.log(`Wrote ${out}: ${builds.length} builds, ${sections.length} sections, ${map.jobs.length} jobs.`);
if (unsorted.length) console.log(`Not in a section yet: ${unsorted.join(', ')}`);
for (const p of problems) console.log(`Problem: ${p}`);
