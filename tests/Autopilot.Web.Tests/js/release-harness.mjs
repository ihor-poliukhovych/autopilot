// Runs the release selector's rules in Node. Usage: node release-harness.mjs <scenario> <jsDir>
import { pathToFileURL } from 'node:url';
import { join } from 'node:path';

const [, , scenario, jsDir] = process.argv;
const m = await import(pathToFileURL(join(jsDir, 'releasemodel.js')).href);
const info = {
  releases: [
    { name: '7.14', state: 'shipped', openTasks: 2 },
    { name: '7.15', state: 'current', openTasks: 5 },
  ],
  current: '7.15',
  withoutRelease: 3,
};
const memory = () => { const mem = new Map(); return { getItem: x => mem.get(x) ?? null, setItem: (x, v) => mem.set(x, v) }; };

if (scenario === 'options') {
  console.log(JSON.stringify({
    options: m.releaseOptions(info),
    noneLeft: m.releaseOptions({ ...info, withoutRelease: 0 }).map(o => o.value),
    empty: m.releaseOptions({ releases: [], withoutRelease: 4 }).map(o => o.value),
  }));
}

if (scenario === 'choice') {
  const store = memory();
  const first = m.chosenRelease(store, 'a', info);
  m.rememberRelease(store, 'a', '7.14');
  const remembered = m.chosenRelease(store, 'a', info);
  const otherProject = m.chosenRelease(store, 'b', info);
  m.rememberRelease(store, 'a', 'gone');
  const gone = m.chosenRelease(store, 'a', info);
  m.rememberRelease(store, 'a', 'none');
  const none = m.chosenRelease(store, 'a', info);
  const noneUnavailable = m.chosenRelease(store, 'a', { ...info, withoutRelease: 0 });
  m.rememberRelease(store, 'a', 'all');
  const all = m.chosenRelease(store, 'a', info);
  const broken = { getItem() { throw new Error('blocked'); }, setItem() { throw new Error('blocked'); } };
  m.rememberRelease(broken, 'a', '7.14');
  console.log(JSON.stringify({
    first, remembered, otherProject, gone, none, noneUnavailable, all,
    withoutReleases: m.chosenRelease(store, 'a', { releases: [], current: null, withoutRelease: 3 }),
    noInfo: m.chosenRelease(store, 'a', null),
    blocked: m.chosenRelease(broken, 'a', info),
  }));
}

if (scenario === 'url') {
  console.log(JSON.stringify({
    all: m.withRelease('/p/x/tasks', 'all'),
    unset: m.withRelease('/p/x/tasks', null),
    one: m.withRelease('/p/x/tasks', '7.15'),
    withQuery: m.withRelease('/p/x/pool?fresh=true', '7.15 beta'),
    none: m.withRelease('/p/x/inbox', 'none'),
  }));
}
