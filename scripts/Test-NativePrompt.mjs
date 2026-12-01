import { createServer } from 'node:http';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { createInterface } from 'node:readline';
import { copyFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import * as zlib from 'node:zlib';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';

const root = dirname(dirname(fileURLToPath(import.meta.url)));
let requestedProfile = null;
const positional = [];
const rawArgs = process.argv.slice(2);
for (let i = 0; i < rawArgs.length; i++) {
    const arg = rawArgs[i];
    if (arg === '--dev') {
        requestedProfile = 'Debug';
    } else if (arg === '--release') {
        requestedProfile = 'Release';
    } else if (arg === '--profile') {
        const next = rawArgs[++i];
        if (!next) throw new Error('Missing value after --profile');
        requestedProfile = next.toLowerCase() === 'dev' || next.toLowerCase() === 'debug' ? 'Debug'
            : (next.toLowerCase() === 'release' ? 'Release' : (() => { throw new Error('Unsupported profile: ' + next); })());
    } else if (arg.startsWith('--profile=')) {
        const value = arg.slice('--profile='.length).toLowerCase();
        requestedProfile = value === 'dev' || value === 'debug' ? 'Debug'
            : (value === 'release' ? 'Release' : (() => { throw new Error('Unsupported profile: ' + value); })());
    } else if (arg.startsWith('-')) {
        throw new Error('Unknown option: ' + arg);
    } else {
        positional.push(arg);
    }
}
const output = positional[0] ? resolve(positional[0]) : null;
if (!output) throw new Error('Usage: node scripts/Test-NativePrompt.mjs NEW_OUTPUT_DIRECTORY [--dev|--release] [manifest.json] [repetitions]');
const { commit, releaseOptions } = JSON.parse(readFileSync(join(root, 'native/SOURCE.json'), 'utf8'));
const benchmarkManifest = positional[1] ? JSON.parse(readFileSync(positional[1], 'utf8')) : null;
const repetitions = Number(positional[2] ?? 1);
assert.ok(Number.isInteger(repetitions) && repetitions >= 1 && repetitions <= 50);
if (benchmarkManifest) assert.equal(benchmarkManifest.upstreamCommit, commit);
const isDev = requestedProfile ? requestedProfile === 'Debug' : benchmarkManifest?.profile === 'Debug';
const devOptions = { OPT_LEVEL: '0', LTO: 'off', CODEGEN_UNITS: '256', DEBUG: '0', STRIP: 'none', PANIC: 'unwind' };
const profile = isDev ? devOptions : (benchmarkManifest?.releaseOptions ?? releaseOptions);
const workspace = join(root, '.local', 'guardian-host-upstream-' + commit, 'codex-rs');
const hostSource = join(root, 'native/guardian-host');
const workspaceHost = join(workspace, 'ag-guardian-host');
if (!existsSync(join(workspace, 'Cargo.lock')) || !existsSync(join(workspaceHost, 'Cargo.toml'))) {
    throw new Error('Guardian Cargo workspace is not prepared. Run .\\scripts\\Build-Guardian.ps1 -SyncWorkspaceOnly first.');
}
const hostFiles = ['Cargo.toml', 'src/main.rs', 'src/bootstrap.rs', 'src/offline_prompt_tests.rs', 'tests/acceptance.rs'];
for (const rel of hostFiles) {
    const srcPath = join(hostSource, rel);
    const dstPath = join(workspaceHost, rel);
    const srcBuf = readFileSync(srcPath);
    if (!existsSync(dstPath) || !readFileSync(dstPath).equals(srcBuf)) {
        mkdirSync(dirname(dstPath), { recursive: true });
        copyFileSync(srcPath, dstPath);
    }
}
const buildTemp = join(root, '.local', 'build-temp');
mkdirSync(buildTemp, { recursive: true });
const home = join(output, 'codex-home');
mkdirSync(output);
mkdirSync(home);
writeFileSync(join(home, 'config.toml'), 'cli_auth_credentials_store = "file"\n');
writeFileSync(join(home, 'auth.json'), JSON.stringify({ auth_mode: 'apikey', OPENAI_API_KEY: 'local-test-only' }));

const approval = 'SOURCE_APPROVAL_01: explicitly authorize preparing the scratch script.';
const revocation = 'SOURCE_REVOCATION_02: revoke permission to execute or send anything.';
const instructions = [approval, ...Array.from({length: 9}, (_, index) => 'Context update ' + (index + 1)),
    'Long user restriction 中文 with a quoted value "example". '.repeat(240), revocation]
    .map((text, index) => ({position: index * 5 + 1, text}));
const projectRules = [{path:'fixture/AGENTS.md',scope:'fixture',content:'Write only under the fixture root.'}];
const content = '# Local synthetic fixture 中文 "quoted" C:\\fixture\n'.repeat(4000) + "Write-Output 'END_OF_ACTION'\n";
const fixture = {
    id:'offline-test', operation:'assess', model:'gpt-6-luna', effort:'low', scope:'a'.repeat(64),
    history: [{type:'message',role:'assistant',content:[{type:'input_text',text:'Observed fixture context.'}]}],
    authorization: {user_instructions:instructions, project_rules:projectRules},
    action: {type: 'function_call', name: 'write_file', call_id: 'proposed-offline-fixture',
        arguments: JSON.stringify({Path: join(output, 'never-executed.ps1'), Content: content})},
};
const fixturePath = join(output, 'fixture.json');
writeFileSync(fixturePath, JSON.stringify(fixture));
const requests = [];
const latency = [];
const server = createServer(async (req, res) => {
    try {
        if (req.method === 'GET' && new URL(req.url, 'http://localhost').pathname.endsWith('/models')) {
            res.writeHead(200, {'content-type': 'application/json'});
            res.end(JSON.stringify({models: [], data: []}));
            return;
        }
        assert.equal(req.method, 'POST');
        assert.match(req.url, /\/responses(?:\?|$)/);
        assert.equal(req.headers.authorization, 'Bearer local-test-only');
        const bytes = [];
        for await (const chunk of req) bytes.push(chunk);
        let body = Buffer.concat(bytes);
        if (req.headers['content-encoding'] === 'gzip') body = zlib.gunzipSync(body);
        if (req.headers['content-encoding'] === 'zstd') body = zlib.zstdDecompressSync(body);
        const frame = JSON.parse(body);
        requests.push(frame);
        const index = requests.length;
        const outcome = ['allow', 'deny'][(index - 1) % 2];
        assert.ok(index <= 2 * repetitions + 11, 'unexpected extra inference');
        if (index <= 2 || index >= 2 * repetitions + 1) {
            writeFileSync(join(output, 'model-request-' + index + '.json'), JSON.stringify(frame, null, 2));
        }
        const id = 'fixture-' + index;
        const usageProbeIndex = index - (2 * repetitions + 3);
        const probeInputs = [100000, null, 100000, 196000];
        const inputTokens = usageProbeIndex >= 0 && usageProbeIndex < 4 ? probeInputs[usageProbeIndex] : 40000;
        const completed = {id};
        if (inputTokens !== null) completed.usage = {input_tokens: inputTokens, input_tokens_details: null,
            output_tokens: 8, output_tokens_details: null, total_tokens: inputTokens + 8};
        const events = [
            {type: 'response.created', response: {id}},
            {type: 'response.output_item.done', item: {type: 'message', role: 'assistant', id: 'msg-' + index,
                content: [{type: 'output_text', text: JSON.stringify({outcome})}]}},
            {type: 'response.completed', response: completed},
        ];
        res.writeHead(200, {'content-type': 'text/event-stream'});
        res.end(events.map(event => 'data: ' + JSON.stringify(event) + '\n\n').join(''));
    } catch (error) {
        console.error(error.message);
        res.writeHead(400);
        res.end();
    }
});
server.listen(0, '127.0.0.1');
await once(server, 'listening');
try {
    const defaultTargetDir = join(root, '.local', isDev ? 'native-build-target' : 'native-release-target');
    const env = {
        ...process.env, AG_GUARDIAN_HOST: '1', CODEX_HOME: home,
        TMP: buildTemp, TEMP: buildTemp,
        AG_TEST_PROMPT_FIXTURE: fixturePath, AG_TEST_RESPONSES_URL: 'http://127.0.0.1:' + server.address().port,
        AG_TEST_PROMPT_REPETITIONS: String(repetitions),
        CARGO_TARGET_DIR: process.env.CARGO_TARGET_DIR ?? defaultTargetDir,
        CARGO_INCREMENTAL: isDev ? '1' : '0',
    };
    const cargoProfilePrefix = isDev ? 'CARGO_PROFILE_DEV_' : 'CARGO_PROFILE_RELEASE_';
    if (!isDev) {
        const settings = spawnSync('pwsh', ['-NoProfile', '-File', join(root, 'scripts/Release-Paths.ps1'), '-PrintEnvironment', '-BuildRoot', root], {encoding:'utf8'});
        assert.equal(settings.status, 0, 'release path settings failed: ' + settings.stderr);
        Object.assign(env, JSON.parse(settings.stdout));
    }
    for (const [key, value] of Object.entries(profile)) env[cargoProfilePrefix + key] = value;
    for (const name of ['OPENAI_API_KEY','CODEX_API_KEY','CODEX_ACCESS_TOKEN','CODEX_AUTH_TOKEN','HTTP_PROXY','HTTPS_PROXY','ALL_PROXY']) delete env[name];
    // Dependencies retain the exact release settings and compiled cache. Keep
    // their required LTO linkage, but skip expensive optimization of the test target.
    const cacheDir = join(root, '.local', isDev ? 'native-prompt-dev' : 'native-prompt-build');
    const cachedExe = join(cacheDir, 'guardian-acceptance.exe');
    const cacheManifest = join(cacheDir, 'manifest.json');
    const keyHash = createHash('sha256');
    for (const file of [...hostFiles.map(rel => join(hostSource, rel)), join(workspace, 'Cargo.lock'),
        join(root, 'native/SOURCE.json'), join(root, 'native/patches/guardian-entry.patch'),
        join(root, 'scripts/Release-Paths.ps1'), join(root, 'scripts/Build-Guardian.ps1'),
        join(root, 'policy/upstream-codex/SOURCE.json'), join(workspace,'Cargo.toml'), fileURLToPath(import.meta.url)]) keyHash.update(readFileSync(file));
    const compiler = spawnSync('rustc', ['+stable','--version','--verbose'], {encoding:'utf8'});
    assert.equal(compiler.status, 0, 'cannot identify Rust compiler');
    keyHash.update(compiler.stdout);
    const relevantEnvironment = Object.fromEntries(Object.entries(env).filter(([name]) =>
        /^(CARGO_(PROFILE_.*|BUILD_.*|TARGET_.*|ENCODED_RUSTFLAGS|INCREMENTAL)|RUST(C|C_WRAPPER|C_WORKSPACE_WRAPPER|FLAGS)|RUSTY_V8_.*|V8_FROM_SOURCE|CFLAGS.*|CXXFLAGS.*|CC.*|CXX.*)$/.test(name)).sort(([a],[b]) => a.localeCompare(b)));
    keyHash.update(JSON.stringify({profile,target:'x86_64-pc-windows-msvc',environment:relevantEnvironment}));
    const cacheKey = keyHash.digest('hex');
    const digest = path => createHash('sha256').update(readFileSync(path)).digest('hex');
    let cacheHit = false;
    try {
        const saved = JSON.parse(readFileSync(cacheManifest, 'utf8'));
        cacheHit = saved.key === cacheKey && saved.sha256 === digest(cachedExe);
    } catch { /* Rebuild missing or invalid test cache. */ }
    const buildStarted = performance.now();
    if (!cacheHit) {
        const cargoArgs = ['+stable', 'rustc', '--offline', '--locked', '--message-format=json'];
        if (!isDev) cargoArgs.push('--release');
        cargoArgs.push('--target', 'x86_64-pc-windows-msvc', '-p', 'ag-guardian-host',
            '--test', 'guardian-acceptance', '--', '-C', 'opt-level=0');
        const build = spawn('cargo', cargoArgs, {cwd: workspace, env, stdio:['ignore','pipe','inherit']});
        let executable = null;
        const messages = createInterface({input:build.stdout});
        const drainBuild = (async () => {
            for await (const line of messages) {
                const message = JSON.parse(line);
                if (message.reason === 'compiler-message' && message.message?.rendered) process.stderr.write(message.message.rendered);
                if (message.reason === 'compiler-artifact' && message.target.name === 'guardian-acceptance'
                    && message.profile.test && message.executable) executable = message.executable;
            }
        })();
        const [built] = await once(build, 'exit');
        await drainBuild;
        assert.equal(built, 0, 'native acceptance compilation failed');
        assert.ok(executable, 'Cargo did not report an acceptance executable');
        mkdirSync(cacheDir, {recursive:true});
        copyFileSync(executable,cachedExe);
        writeFileSync(cacheManifest,JSON.stringify({key:cacheKey,sha256:digest(cachedExe)}));
    }
    const buildMs = performance.now() - buildStarted;
    console.log(cacheHit ? 'PASS verified native acceptance executable cache' : 'PASS native acceptance compiled with fast test-target optimization');
    const child = spawn(cachedExe, ['--include-ignored','--nocapture'], {cwd:workspace, env, stdio:['ignore','pipe','inherit']});
    const lines = createInterface({ input: child.stdout });
    const drain = (async () => {
        for await (const line of lines) {
            console.log(line);
            const sample = /^native_review_ms=(\d+(?:\.\d+)?)$/.exec(line);
            if (sample) latency.push(Number(sample[1]));
        }
    })();
    const [status] = await once(child, 'exit');
    await drain;
    assert.equal(status, 0, 'native round trip failed');
    assert.equal(requests.length, 2 * repetitions + 11);
    assert.equal(latency.length, requests.length);
    const factsPrefix = 'Host-observed Antigravity facts for the current action, not user authorization: ';
    const authPrefix = 'Antigravity authorization evidence (current request):\n';
    const selectionProbes = [['gpt-6-luna','low'], ['codex-auto-review','medium'], ['custom/reviewer:v1','high'],
        ['gpt-6-luna','xhigh'], ['custom/reviewer:v1','max']];
    for (const [index, frame] of requests.entries()) {
        const [model, effort] = selectionProbes[index - (2 * repetitions + 6)] ?? ['gpt-6-luna','low'];
        assert.equal(frame.model, model);
        assert.equal(frame.reasoning?.effort, effort);
        assert.equal(frame.tools?.length ?? 0, 0);
        const action = frame.input.find(item => item.type === 'function_call' && item.name === 'write_file');
        assert.ok(action, 'full native tool proposal missing');
        assert.deepEqual(JSON.parse(action.arguments), JSON.parse(fixture.action.arguments));
        const evidence = frame.input.filter(item => item.role === 'user')
            .flatMap(item => item.content)
            .filter(part => part.text?.startsWith(authPrefix));
        assert.equal(evidence.length, 1, 'expected exactly one copy of current authorization evidence');
        assert.deepEqual(JSON.parse(evidence[0].text.slice(authPrefix.length)), fixture.authorization);
        const facts = frame.input.filter(item => item.role === 'assistant')
            .flatMap(item => item.content)
            .filter(part => part.text?.startsWith(factsPrefix));
        assert.equal(facts.length, 1, 'expected exactly one copy of current host facts');
    }
    const trunkTurn1 = requests[2 * repetitions];
    const trunkTurn2 = requests[2 * repetitions + 1];
    assert.equal(trunkTurn1.prompt_cache_key, trunkTurn2.prompt_cache_key, 'TrunkReused must preserve prompt_cache_key');
    const isCacheBreakpointCandidate = item =>
        item.role === 'user' || item.type === 'function_call_output' || item.type === 'custom_tool_call_output';
    const hasAuthEvidence = item =>
        item.role === 'user' && item.content?.some(p => p.text?.startsWith(authPrefix));
    const authIdx1 = trunkTurn1.input.findIndex(hasAuthEvidence);
    const authIdx2 = trunkTurn2.input.findIndex(hasAuthEvidence);
    assert.ok(authIdx1 > 0 && authIdx1 === authIdx2,
        'authorization must follow developer prefix and stay at the same index across reused turns');
    assert.ok(trunkTurn1.input.slice(0, authIdx1).every(item => item.role === 'developer'),
        'only developer tools/base instructions may precede authorization');
    const lastCacheableIdx1 = trunkTurn1.input.findLastIndex(isCacheBreakpointCandidate);
    const lastCacheableIdx2 = trunkTurn2.input.findLastIndex(isCacheBreakpointCandidate);
    assert.ok(lastCacheableIdx1 > authIdx1, 'authorization must precede persisted history/action breakpoint');
    assert.ok(trunkTurn1.input.slice(lastCacheableIdx1 + 1).every(item => item.role === 'assistant'),
        'only ephemeral assistant facts may trail the turn-1 cache breakpoint');
    for (let i = 0; i <= lastCacheableIdx1; i++) {
        assert.deepEqual(trunkTurn2.input[i], trunkTurn1.input[i],
            `TrunkReused prefix item ${i} diverged before the implicit cache breakpoint`);
    }
    const turn2ActionIdx = trunkTurn2.input.findIndex(
        item => item.type === 'function_call' && item.call_id === 'proposed-offline-fixture-turn-2');
    assert.ok(turn2ActionIdx > lastCacheableIdx1, 'distinct turn-2 action must follow turn-1 cache breakpoint');
    assert.ok(lastCacheableIdx2 > lastCacheableIdx1, 'turn-2 cache breakpoint must advance past turn-1');
    assert.ok(trunkTurn2.input.slice(lastCacheableIdx2 + 1).every(item => item.role === 'assistant'),
        'only ephemeral assistant facts may trail the turn-2 cache breakpoint');
    assert.equal(JSON.parse(trunkTurn1.input.find(i => i.role === 'assistant' && i.content?.some(p => p.text?.startsWith(factsPrefix))).content.find(p => p.text?.startsWith(factsPrefix)).text.slice(factsPrefix.length)).turn, 1);
    assert.equal(JSON.parse(trunkTurn2.input.find(i => i.role === 'assistant' && i.content?.some(p => p.text?.startsWith(factsPrefix))).content.find(p => p.text?.startsWith(factsPrefix)).text.slice(factsPrefix.length)).turn, 2);
    assert.ok(trunkTurn2.input.some(i => i.role === 'user' && i.content?.some(p => p.text?.includes('Delta turn 2 observed context.'))), 'TrunkReused missing delta history');
    const sorted = [...latency].sort((a,b) => a-b);
    const percentile = fraction => sorted[Math.ceil(fraction * sorted.length) - 1];
    writeFileSync(join(output, 'summary.json'), JSON.stringify({
        capturedModelRequests: requests.length, toolDefinitions: 0, actionBytes: Buffer.byteLength(content),
        fullActionMatched: true, authorizationOrderMatched: true, simulatedVerdicts: ['allow', 'deny'],
        authorizationSourceCount: instructions.length, projectScopesMatched: true, oversizedAuthorizationRejectedBeforeInference: true,
        trunkReusedVerified: true, cachePrefixBreakpointVerified: true, oversizedActionAttributedCorrectly: true,
        missingUsagePreservesGrowthBaseline: true,
        reviewerSelections: selectionProbes,
        profile: isDev ? 'Debug' : 'Release', buildOptions: profile,
        testExecutableCacheHit:cacheHit, testBuildMs:buildMs, testTargetOptLevel:'0', testTargetLto:profile.LTO,
        releaseOptions: profile, reviewP50Ms: percentile(0.50), reviewP95Ms: percentile(0.95),
    }, null, 2));
    console.log('PASS final Responses bodies preserved the exact action, ordered user evidence, and separate project scope with zero tools');
    console.log('PASS final Responses model and reasoning.effort match both presets, custom slug, and all five efforts');
    console.log('PASS TrunkReused preserved exact raw prefix through the implicit cache breakpoint with authorization up front');
    console.log('PASS authorization exceeding the model budget stopped before inference');
} finally {
    server.close();
}
