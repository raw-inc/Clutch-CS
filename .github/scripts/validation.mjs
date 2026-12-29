import { appendFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';

const regression = {
    release_rules: 'Release and validation rules',
    media_tools: 'Media test tools',
    platform_tests: 'Versioning and platform scripts',
    unit_tests: 'Unit tests',
    client_tests: 'Client tests',
    installer_tests: 'Installer regression tests',
    integration_tests: 'Integration tests',
    performance_tests: 'Performance tests',
};
const installation = {
    native_capture_tests: 'Packaged native capture tests',
    install_tests: 'Installation lifecycle tests',
    offline_install_tests: 'Offline installation and cluster join',
};
const skipInputs = {
    release_rules: 'skip_scripts',
    platform_tests: 'skip_scripts',
    unit_tests: 'skip_unit',
    client_tests: 'skip_client',
    installer_tests: 'skip_installer',
    integration_tests: 'skip_integration',
    performance_tests: 'skip_performance',
};
const stages = { ...regression, ...installation };
const precedence = ['failure', 'cancelled', 'success', 'skipped'];

// continue-on-error で後続の処理に進んだ場合も、試験自体の成否を使います。
export function validationReport(steps, previous = {}) {
    const current = Object.fromEntries(Object.keys(stages).map(id => [id, steps[id]?.outcome ?? 'skipped']));
    if (current.media_tools === 'success' && steps.media_tools.outputs?.available === 'false') {
        current.media_tools = 'skipped';
    }
    return mergeResults(current, previous);
}

function mergeResults(first, second) {
    const results = Object.entries(stages).map(([id, name]) => {
        const outcomes = [first[id] ?? 'skipped', second[id] ?? 'skipped'];
        for (const outcome of outcomes) {
            if (!precedence.includes(outcome)) throw new Error(`Unexpected test outcome for ${id}: ${outcome}`);
        }
        const outcome = precedence.find(value => outcomes.includes(value));
        return { id, name, outcome };
    });
    return { failed: results.some(result => result.outcome === 'failure' || result.outcome === 'cancelled'), results };
}

function completedResults(name, job, expected, inputs) {
    if (job?.result !== 'success' || !job.outputs?.test_results) {
        throw new Error(`Missing results or unsuccessful job: ${name} (${job?.result ?? 'missing'})`);
    }
    const outcomes = JSON.parse(job.outputs.test_results);
    if (Object.keys(outcomes).some(id => !Object.hasOwn(expected, id))) {
        throw new Error(`Unexpected stages in ${name} results.`);
    }
    for (const id of Object.keys(expected)) {
        const outcome = outcomes[id];
        // FFmpeg を取得できなかった場合と、準備処理の結果が届かなかった場合を区別します。
        if (id === 'media_tools' && outcome === 'unavailable') {
            outcomes[id] = 'skipped';
            continue;
        }
        const skipped = Object.hasOwn(skipInputs, id) && inputs[skipInputs[id]] === true;
        if (skipped ? outcome !== 'skipped' : !['success', 'failure'].includes(outcome)) {
            throw new Error(`Incomplete or unexpected validation result for ${id}: ${outcome}`);
        }
    }
    return outcomes;
}

// 配布を始めるタイミングは異なっても、必要な配布結果は一つだけです。
// ビルド失敗や結果の欠落は通常の試験失敗と区別し、Release の公開に進ませません。
export function combineJobs(jobs, inputs) {
    const tests = completedResults('tests', jobs.tests, regression, inputs);
    const packages = ['package', 'package_after_tests'].filter(name => jobs[name]?.result !== 'skipped');
    if (packages.length !== (inputs.skip_package ? 0 : 1)) {
        throw new Error('Expected exactly one package job unless packaging was explicitly skipped.');
    }
    const packaged = inputs.skip_package ? {} : completedResults(packages[0], jobs[packages[0]], installation, inputs);
    return mergeResults(tests, packaged);
}

function windowsReport(mode, steps) {
    if (mode !== 'tests' && mode !== 'package') throw new Error('Expected tests, package or combine.');
    const scope = mode === 'tests' ? regression : installation;
    const report = validationReport(steps);
    // 別ジョブの工程を未実施として表示せず、自分が担当した工程だけを渡します。
    report.results = report.results.filter(({ id }) => Object.hasOwn(scope, id));
    if (mode === 'tests' && steps.media_tools?.outcome === 'success') {
        const available = steps.media_tools.outputs?.available;
        if (!['true', 'false'].includes(available)) throw new Error('Missing media tool availability.');
        if (available === 'false') report.results.find(result => result.id === 'media_tools').outcome = 'unavailable';
    }
    return report;
}

async function main() {
    const mode = process.argv[2];
    const report = mode === 'combine'
        ? combineJobs(JSON.parse(process.env.VALIDATION_JOBS), JSON.parse(process.env.VALIDATION_INPUTS))
        : windowsReport(mode, JSON.parse(process.env.VALIDATION_STEPS));
    const outcomes = Object.fromEntries(report.results.map(result => [result.id, result.outcome]));
    await appendFile(process.env.GITHUB_OUTPUT, `tests_failed=${report.failed}\ntest_results=${JSON.stringify(outcomes)}\n`);
    const summary = ['### Test results', '', '| Stage | Result |', '| --- | --- |',
        ...report.results.map(result => `| ${result.name} | ${result.outcome} |`), ''];
    await appendFile(process.env.GITHUB_STEP_SUMMARY, summary.join('\n'));
    if (report.failed) console.error('::warning::Validation stages failed. Review the test results before using the build.');
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
    await main();
}
