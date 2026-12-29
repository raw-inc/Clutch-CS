import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { data, Evaluator, Lexer, Parser } from '@actions/expressions';
import { load } from 'js-yaml';

function workflow(file) {
    return load(readFileSync(new URL('../workflows/' + file, import.meta.url), 'utf8'));
}

const validate = workflow('validate.yml');
const release = workflow('release.yml').jobs;
const { tests, package: parallel, package_after_tests: serial, summary } = validate.jobs;
const defaults = Object.fromEntries(Object.entries(validate.on.workflow_dispatch.inputs).map(([key, input]) => [key, input.default]));
const runners = { TEST_WINDOWS_RUNNER: 'regression', RELEASE_WINDOWS_RUNNER: 'distribution' };

// ワークフローと同じ式を評価します。実行時にしか得られない取消状態はケースごとに指定します。
function evaluate(expression, context, cancelled = false) {
    const source = expression.trim().replace(/^\$\{\{(.*)\}\}$/su, '$1');
    const status = { name: 'cancelled', minArgs: 0, maxArgs: 0, call: () => new data.BooleanData(cancelled) };
    const syntax = new Parser(new Lexer(source).lex().tokens, Object.keys(context), [status]).parse();
    const values = JSON.parse(JSON.stringify(context), data.reviver);
    return new Evaluator(syntax, values, new Map([[status.name, status]])).evaluate().coerceString();
}

function schedule(inputs, { event = 'workflow_dispatch', vars = runners, result = 'success', packageResult = 'success', cancelled = false } = {}) {
    const context = { github: { event_name: event }, inputs, vars };
    const runsParallel = evaluate(parallel.if, context) === 'true';
    const needs = { tests: { result }, package: { result: runsParallel ? packageResult : 'skipped' } };
    const runsSerial = evaluate(serial.if, { ...context, needs }, cancelled) === 'true';
    return [runsParallel, runsSerial];
}

test('full validation and Release start independent jobs on separate runners and join all paths', () => {
    assert.equal(tests.needs, undefined);
    assert.equal(parallel.needs, undefined);
    assert.deepEqual(new Set(serial.needs), new Set(['tests', 'package']));
    assert.deepEqual(new Set(summary.needs), new Set(['tests', 'package', 'package_after_tests']));
    assert.equal(evaluate(tests['runs-on'], { vars: runners }), 'regression');
    assert.equal(evaluate(parallel['runs-on'], { vars: runners }), 'distribution');
    assert.deepEqual(schedule(defaults), [true, false]);
    const inputs = { tag: 'v1.0.0', version: '1.0.0', sha: 'revision' };
    assert.deepEqual(schedule(inputs, { event: 'pull_request' }), [true, false]);
    for (const job of [tests, parallel, serial, summary]) {
        const checkout = job.steps.find(step => step.uses?.startsWith('actions/checkout@'));
        assert.equal(evaluate(checkout.with.ref, { inputs, github: { sha: 'event' } }), 'revision');
        assert.equal(evaluate(checkout.with.ref, { inputs: defaults, github: { sha: 'event' } }), 'event');
    }
    assert.equal(evaluate(summary.if, {}), 'true');
    assert.equal(evaluate(summary.if, {}, true), 'false');
});

test('job and reusable workflow outputs carry the combined result back to Release', () => {
    const local = { test_results: '{"unit_tests":"failure"}' };
    for (const job of [tests, parallel, serial]) {
        const context = { steps: { validation_summary: { outputs: local } } };
        assert.equal(evaluate(job.outputs.test_results, context), local.test_results);
    }
    const all = { tests_failed: 'true', test_results: '{"unit_tests":"failure","install_tests":"success"}' };
    const steps = { summary: { outputs: all } };
    const jobs = { summary: { outputs: {} }, package: { outputs: { tests_failed: 'false' } } };
    for (const [id, value] of Object.entries(all)) {
        jobs.summary.outputs[id] = evaluate(summary.outputs[id], { steps });
        assert.equal(evaluate(validate.on.workflow_call.outputs[id].value, { jobs }), value);
    }
});

test('every combination of manual filters and switches selects at most one package procedure', () => {
    const keys = Object.keys(defaults);
    for (let mask = 0; mask < 2 ** keys.length; mask++) {
        const inputs = { ...defaults };
        for (const [index, key] of keys.entries()) {
            if (mask & (1 << index)) inputs[key] = key.endsWith('_filter') ? 'FullyQualifiedName~Sample' : true;
        }
        assert.deepEqual(schedule(inputs), [mask === 0, mask !== 0 && !inputs.skip_package], JSON.stringify(inputs));
    }
});

test('missing or identical runner labels use the same package steps sequentially', () => {
    for (const key of ['runs-on', 'timeout-minutes', 'steps', 'outputs', 'env']) {
        assert.deepEqual(serial[key], parallel[key]);
    }
    for (const vars of [{}, { ...runners, RELEASE_WINDOWS_RUNNER: runners.TEST_WINDOWS_RUNNER }]) {
        assert.deepEqual(schedule(defaults, { vars }), [false, true]);
        assert.deepEqual(schedule({}, { vars, event: 'pull_request' }), [false, true]);
    }
});

test('stopping at a failed stage prevents a later package start, and a failed package is not retried', () => {
    const stop = { ...defaults, stop_on_failure: true };
    for (const result of ['failure', 'cancelled', 'skipped']) {
        assert.deepEqual(schedule(stop, { result }), [false, false]);
        assert.deepEqual(schedule({ ...defaults, skip_unit: true }, { result }), [false, false]);
    }
    assert.deepEqual(schedule(stop, { cancelled: true }), [false, false]);
    for (const packageResult of ['failure', 'cancelled']) {
        assert.deepEqual(schedule(defaults, { packageResult }), [true, false]);
    }
    const reporting = [...tests.steps, ...serial.steps].filter(step => step.id && step.id !== 'validation_summary');
    for (const step of reporting) {
        const github = { event_name: 'workflow_dispatch' };
        assert.equal(evaluate(step['continue-on-error'], { github, inputs: stop }), 'false');
        assert.equal(evaluate(step['continue-on-error'], { github, inputs: defaults }), 'true');
        assert.equal(evaluate(step['continue-on-error'], { github: { event_name: 'pull_request' }, inputs: {} }), 'true');
    }
});

test('Release reports test failures independently, but requires complete results before publishing', () => {
    const version = { result: 'success', outputs: { linux_amd64: 'false' } };
    const context = (result, outputs) => ({ needs: { version, windows: { result, outputs }, linux: { result: 'skipped' } } });
    for (const failed of ['true', 'false']) {
        const outputs = { tests_failed: failed, test_results: JSON.stringify({ unit_tests: failed === 'true' ? 'failure' : 'success' }) };
        const inputs = context('success', outputs);
        assert.equal(evaluate(release['test-results'].if, inputs), failed);
        assert.equal(evaluate(release.publish.if, inputs), 'true');
        assert.equal(evaluate(release.publish.if, inputs, true), 'false');
        for (const result of ['failure', 'cancelled', 'skipped']) {
            assert.equal(evaluate(release.publish.if, context(result, outputs)), 'false');
        }
        const manual = { github: { event_name: 'workflow_dispatch' }, steps: { summary: { outputs } } };
        assert.equal(evaluate(summary.steps.at(-1).if, manual), failed);
        assert.equal(evaluate(summary.steps.at(-1).if, { ...manual, github: { event_name: 'pull_request' } }), 'false');
    }
    for (const output of [{}, { tests_failed: 'false' }, { test_results: '{}' }]) {
        assert.equal(evaluate(release.publish.if, context('success', output)), 'false');
        assert.equal(evaluate(release['test-results'].if, context('success', output)), 'true');
    }
    for (const result of ['success', 'failure', 'skipped', 'cancelled']) {
        const published = { needs: { version, publish: { result } } };
        assert.equal(evaluate(release['sync-develop'].if, published), String(result === 'success'));
    }
});

const debian = workflow('debian.yml');
const debianReport = release['linux-test-results'];
const debianJob = debian.jobs.package;

// continue-on-error 後の conclusion だけでは試験の失敗を判定できないため、実際の出力経路をたどります。
function debianResults(outcome) {
    const steps = { tests: { outcome, conclusion: 'success' } };
    const outputs = Object.fromEntries(Object.entries(debianJob.outputs)
        .map(([key, expression]) => [key, evaluate(expression, { steps })]));
    const jobs = { package: { outputs } };
    return Object.fromEntries(Object.entries(debian.on.workflow_call.outputs)
        .map(([key, definition]) => [key, evaluate(definition.value, { jobs })]));
}

function releaseContext(enabled, linuxResult, linuxOutcome, windowsFailed = 'false') {
    const steps = { plan: { outputs: { eligible: 'true', linuxAmd64: enabled } } };
    const version = {
        result: 'success',
        outputs: {
            eligible: evaluate(release.version.outputs.eligible, { steps }),
            linux_amd64: evaluate(release.version.outputs.linux_amd64, { steps }),
        },
    };
    const windowsStatus = windowsFailed === 'true' ? 'failure' : 'success';
    const windows = { result: 'success', outputs: { tests_failed: windowsFailed, test_results: JSON.stringify({ unit_tests: windowsStatus }) } };
    const linux = { result: linuxResult, outputs: debianResults(linuxOutcome) };
    return { needs: { version, windows, linux } };
}

test('Debian is off by default and only a deliberately skipped Linux job permits Windows-only publication', () => {
    const plan = release.version.steps.find(step => step.id === 'plan');
    assert.equal(plan.env.RELEASE_LINUX_AMD64, 'false');
    assert.deepEqual(new Set(release.publish.needs), new Set(['version', 'windows', 'linux']));
    assert.deepEqual(new Set(debianReport.needs), new Set(['version', 'linux']));
    assert.deepEqual(new Set(release['sync-develop'].needs), new Set(['version', 'publish']));
    const artifact = release.publish.steps.find(step => step.with?.name === 'release-linux-amd64');
    const publish = release.publish.steps.find(step => step.env?.RELEASE_LINUX_AMD64);
    for (const enabled of ['false', 'true']) {
        const context = releaseContext(enabled, enabled === 'true' ? 'success' : 'skipped', 'success');
        assert.equal(evaluate(release.windows.if, context), 'true');
        assert.equal(evaluate(release.linux.if, context), enabled);
        assert.equal(evaluate(artifact.if, context), enabled);
        assert.equal(evaluate(publish.env.RELEASE_LINUX_AMD64, context), enabled);
        assert.equal(evaluate(release.publish.if, context), 'true');
        assert.equal(evaluate(debianReport.if, context), 'false');
        assert.equal(evaluate(release.publish.if, context, true), 'false');
        for (const job of ['version', 'windows', 'linux']) {
            const missing = structuredClone(context);
            delete missing.needs[job];
            assert.equal(evaluate(release.publish.if, missing), 'false', job);
        }
        for (const bad of ['failure', 'cancelled', 'skipped', undefined]) {
            const incomplete = structuredClone(context);
            incomplete.needs.version.result = bad;
            assert.equal(evaluate(release.publish.if, incomplete), 'false');
            incomplete.needs.version.result = 'success';
            incomplete.needs.windows.result = bad;
            assert.equal(evaluate(release.publish.if, incomplete), 'false');
        }
        for (const key of ['tests_failed', 'test_results']) {
            const incomplete = structuredClone(context);
            delete incomplete.needs.windows.outputs[key];
            assert.equal(evaluate(release.publish.if, incomplete), 'false');
        }
    }
    for (const selection of [undefined, '', 'invalid']) {
        assert.equal(evaluate(release.publish.if, releaseContext(selection, 'skipped')), 'false');
        assert.equal(evaluate(release.publish.if, releaseContext(selection, 'success', 'success')), 'false');
    }
    for (const result of ['failure', 'cancelled', 'success', undefined]) {
        const context = releaseContext('false', result, 'success');
        assert.equal(evaluate(release.publish.if, context), 'false');
        assert.equal(evaluate(debianReport.if, context), 'false');
    }
});

test('reported test failures do not suppress a complete release or its subsequent sync', () => {
    assert.equal(debianJob.steps.find(step => step.id === 'tests')['continue-on-error'], true);
    const manualFailure = debianJob.steps.at(-1);
    for (const outcome of ['success', 'failure']) {
        const failed = String(outcome === 'failure');
        const steps = { tests: { outcome, conclusion: 'success' } };
        assert.equal(evaluate(manualFailure.if, { github: { event_name: 'workflow_dispatch' }, steps }), failed);
        assert.equal(evaluate(manualFailure.if, { github: { event_name: 'pull_request' }, steps }), 'false');
        for (const windowsFailed of ['true', 'false']) {
            const context = releaseContext('true', 'success', outcome, windowsFailed);
            assert.equal(evaluate(debianReport.if, context), failed);
            assert.equal(evaluate(release['test-results'].if, context), windowsFailed);
            assert.equal(evaluate(release.publish.if, context), 'true');
            assert.equal(evaluate(release['sync-develop'].if, { needs: {
                version: context.needs.version, publish: { result: 'success' },
            } }), 'true');
        }
    }
});

test('missing Linux results, cancelled or skipped jobs and inconsistent outputs block the six-asset release', () => {
    const rejected = context => {
        assert.equal(evaluate(release.publish.if, context), 'false');
        assert.equal(evaluate(debianReport.if, context), 'true');
    };
    for (const result of ['failure', 'cancelled', 'skipped', undefined]) {
        rejected(releaseContext('true', result, 'success'));
    }
    for (const outcome of ['skipped', 'cancelled', '', undefined]) {
        rejected(releaseContext('true', 'success', outcome));
        const steps = { tests: { outcome } };
        assert.equal(evaluate(debianJob.steps.at(-1).if, { github: { event_name: 'workflow_dispatch' }, steps }), 'true');
    }
    for (const outputs of [undefined, {}, { tests_failed: 'false' }, { test_results: 'success' },
        { tests_failed: 'true', test_results: 'success' }, { tests_failed: 'false', test_results: 'failure' }]) {
        const context = releaseContext('true', 'success', 'success');
        context.needs.linux.outputs = outputs;
        rejected(context);
    }
    const cancelled = releaseContext('true', 'success', 'failure');
    assert.equal(evaluate(debianReport.if, cancelled, true), 'false');
    assert.equal(evaluate(release.publish.if, cancelled, true), 'false');
    const missing = releaseContext('true', 'success', 'success');
    delete missing.needs.linux;
    rejected(missing);
});
