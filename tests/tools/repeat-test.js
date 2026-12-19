// Runs one test class many times with `dotnet test --no-build`, several runs at once, to find flaky tests.
// Build first (`dotnet build Autopilot.slnx`), then:
//   node tests/tools/repeat-test.js <test project folder> <test class> [runs=20] [parallel=3]
// Example: node tests/tools/repeat-test.js Autopilot.Core.Tests RestartContinuationTests 30 3
// Prints the pass and fail counts and the first lines of the first failures.
const { spawn } = require('child_process');
const path = require('path');

const [proj, cls, runsArg, parArg] = process.argv.slice(2);
if (!proj || !cls) {
  console.error('usage: node tests/tools/repeat-test.js <test project folder> <test class> [runs] [parallel]');
  process.exit(2);
}
const runs = Number(runsArg || 20);
const parallel = Number(parArg || 3);
const root = path.resolve(__dirname, '..', '..');
const project = path.join(root, 'tests', proj);

let started = 0;
let running = 0;
let pass = 0;
const failures = [];

function launch() {
  while (running < parallel && started < runs) {
    const id = ++started;
    running++;
    const child = spawn(
      'dotnet',
      ['test', project, '--no-build', '--filter', `FullyQualifiedName~${cls}`, '--nologo', '-v', 'q'],
      { cwd: root });
    let out = '';
    child.stdout.on('data', d => (out += d));
    child.stderr.on('data', d => (out += d));
    child.on('close', code => {
      running--;
      if (code === 0) {
        pass++;
      } else {
        const lines = out.split('\n').filter(l => /Failed |Error Message|Assert|Expected|Actual|Exception|   at /.test(l));
        failures.push(`--- run ${id} (exit ${code})\n` + lines.slice(0, 25).join('\n'));
      }
      if (started >= runs && running === 0) {
        console.log(`${proj} ${cls}: runs=${runs} pass=${pass} fail=${failures.length}`);
        failures.slice(0, 3).forEach(f => console.log(f));
      } else {
        launch();
      }
    });
  }
}
launch();
