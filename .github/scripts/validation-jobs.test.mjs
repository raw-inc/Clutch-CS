import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { combineJobs } from './validation.mjs';

const tests = {
    release_rules: 'success', media_tools: 'success', platform_tests: 'success', unit_tests: 'success',
    client_tests: 'success', installer_tests: 'success', integration_tests: 'success', performance_tests: 'success',
};
const packaged = { native_capture_tests: 'success', install_tests: 'success', offline_install_tests: 'success' };
const skipped = { result: 'skipped', outputs: {} };

function completed(outcomes) {
    return { result: 'success', outputs: { test_results: JSON.stringify(outcomes) } };
}

function full() {
    return { tests: completed(tests), package: completed(packaged), package_after_tests: skipped };
}

test('both Windows jobs contribute their own outcomes regardless of completion order', () => {
    for (const regression of ['success', 'failure']) {
        for (const install of ['success', 'failure']) {
            const first = completed({ ...tests, unit_tests: regression });
            const second = completed({ ...packaged, install_tests: install });
            const a = combineJobs({ tests: first, package: second, package_after_tests: skipped }, {});
            const b = combineJobs({ package_after_tests: skipped, package: second, tests: first }, {});
            assert.deepEqual(a, b);
            assert.equal(a.failed, regression === 'failure' || install === 'failure');
            assert.deepEqual(Object.fromEntries(a.results.map(r => [r.id, r.outcome])),
                { ...tests, ...packaged, unit_tests: regression, install_tests: install });
        }
    }
});

test('manual selection accounts for both script stages and an intentional package skip', () => {
    const inputs = { skip_scripts: true, skip_unit: true, skip_client: true, skip_installer: true,
        skip_integration: true, skip_performance: true };
    const chosen = Object.fromEntries(Object.keys(tests).map(id => [id, id === 'media_tools' ? 'success' : 'skipped']));
    const jobs = { tests: completed(chosen), package: skipped, package_after_tests: completed(packaged) };
    const report = combineJobs(jobs, inputs);
    assert.equal(report.failed, false);
    assert.deepEqual(report.results.filter(r => r.outcome === 'success').map(r => r.id), ['media_tools', ...Object.keys(packaged)]);
    const noPackage = combineJobs({ ...jobs, package_after_tests: skipped }, { ...inputs, skip_package: true });
    assert.equal(noPackage.results.filter(r => r.outcome === 'success').length, 1);
    assert.throws(() => combineJobs(jobs, { ...inputs, skip_package: true }));
    assert.throws(() => combineJobs(jobs, { ...inputs, skip_scripts: false }), /release_rules/u);
    assert.throws(() => combineJobs(full(), { skip_client: true }), /client_tests/u);
});

test('missing output, cancellation and infrastructure failures cannot authorize publication', () => {
    for (const name of ['tests', 'package']) {
        for (const bad of [{ result: 'success', outputs: {} }, { result: 'success', outputs: { test_results: '' } },
            { result: 'success', outputs: { test_results: '{' } }, completed({}), undefined,
            ...['failure', 'cancelled', 'skipped'].map(result => ({ ...full()[name], result }))]) {
            assert.throws(() => combineJobs({ ...full(), [name]: bad }, {}));
        }
    }
    assert.throws(() => combineJobs({ ...full(), package_after_tests: completed(packaged) }, {}));
    assert.throws(() => combineJobs({ ...full(), package: skipped, package_after_tests: { result: 'failure' } }, {}));
    assert.throws(() => combineJobs({ ...full(), package: completed({ ...packaged, unit_tests: 'success' }) }, {}));
    for (const outcome of ['cancelled', 'skipped', 'invalid', undefined]) {
        assert.throws(() => combineJobs({ ...full(), tests: completed({ ...tests, media_tools: outcome }) }, {}), /media_tools/u);
        assert.throws(() => combineJobs({ ...full(), package: completed({ ...packaged, offline_install_tests: outcome }) }, {}), /offline_install_tests/u);
    }
});

test('a failing filtered suite remains a test failure with or without packaging', () => {
    for (const id of ['unit', 'integration', 'performance']) {
        const inputs = { [id + '_filter']: 'FullyQualifiedName~NoMatchingTest' };
        const failed = completed({ ...tests, [id + '_tests']: 'failure' });
        const jobs = { tests: failed, package: skipped, package_after_tests: completed(packaged) };
        assert.equal(combineJobs(jobs, inputs).failed, true);
        assert.equal(combineJobs({ ...jobs, package_after_tests: skipped }, { ...inputs, skip_package: true }).failed, true);
    }
});

test('the command combines independent job outputs without hiding unavailable media or continued failures', async context => {
    const directory = await mkdtemp(join(tmpdir(), 'clutch-job-results-'));
    context.after(() => rm(directory, { recursive: true, force: true }));
    async function run(mode, values) {
        const output = join(directory, mode);
        const summary = output + '.md';
        const env = { ...process.env, ...values, GITHUB_OUTPUT: output, GITHUB_STEP_SUMMARY: summary };
        execFileSync(process.execPath, [fileURLToPath(new URL('./validation.mjs', import.meta.url)), mode], { stdio: 'pipe', env });
        const lines = (await readFile(output, 'utf8')).trim().split('\n');
        const outputs = Object.fromEntries(lines.map(line => {
            const i = line.indexOf('=');
            return [line.slice(0, i), line.slice(i + 1)];
        }));
        assert.ok((await readFile(summary, 'utf8')).length > 0);
        return { result: 'success', outputs };
    }

    function steps(outcomes) {
        return Object.fromEntries(Object.entries(outcomes).map(([id, outcome]) => [id, { outcome, conclusion: 'success' }]));
    }
    const testSteps = steps({ ...tests, integration_tests: 'failure' });
    testSteps.media_tools.outputs = { available: 'false' };
    const jobs = {
        package: await run('package', { VALIDATION_STEPS: JSON.stringify(steps(packaged)) }),
        package_after_tests: skipped,
        tests: await run('tests', { VALIDATION_STEPS: JSON.stringify(testSteps) }),
    };
    assert.equal(jobs.package.outputs.tests_failed, 'false');
    assert.equal(jobs.tests.outputs.tests_failed, 'true');
    const { outputs } = await run('combine', { VALIDATION_JOBS: JSON.stringify(jobs), VALIDATION_INPUTS: '{}' });
    assert.equal(outputs.tests_failed, 'true');
    assert.deepEqual(JSON.parse(outputs.test_results), { ...tests, ...packaged, integration_tests: 'failure', media_tools: 'skipped' });
});
