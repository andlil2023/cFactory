import assert from 'node:assert/strict';
import { test } from 'node:test';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { workspaceTools } from './workspace.mjs';

test('test result lookup is opt-in read-only and cannot select another run or execute tests', async t => {
    const cwd = fs.mkdtempSync(path.join(os.tmpdir(), 'cf-results-'));
    t.after(() => fs.rmSync(cwd, { recursive: true, force: true }));
    const calls = [];
    const lookup = (...args) => { calls.push(args); return '{"status":"observed","results":[{"outcome":"Passed"}]}'; };
    for (const profile of ['none', 'edit'])
        assert.ok(!workspaceTools(profile, cwd, undefined, undefined, lookup).some(t => t.name === 'factory_test_results'));
    assert.ok(!workspaceTools('read', cwd).some(t => t.name === 'factory_test_results'));
    const tools = workspaceTools('read', cwd, undefined, undefined, lookup);
    assert.deepEqual(tools.map(t => t.name), ['workspace_read', 'workspace_list', 'workspace_search', 'factory_test_results']);
    const tool = tools.find(t => t.name === 'factory_test_results');
    const reply = await tool.execute('1', { identity: 'App.Tests.Case', offset: 50 });
    assert.match(reply.content[0].text, /Passed/);
    assert.deepEqual(calls, [['App.Tests.Case', 50]]);
    for (const args of [{ identity: 'App.Case', execution: 1 }, { identity: 'App.Case', offset: -1 },
        { identity: 'App.Case', offset: '0' }, { identity: '' }, { identity: 'App.Case', command: 'dotnet test' }])
        await assert.rejects(() => tool.execute('bad', args), /exact test identity/);
    assert.equal(calls.length, 1);
});
