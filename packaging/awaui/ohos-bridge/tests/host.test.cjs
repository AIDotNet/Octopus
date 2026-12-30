// Run with node --test host.test.cjs. Use the compiler bundled with the HarmonyOS SDK.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const sdk = process.env.OHOS_SDK_ROOT ?? '/Applications/DevEco-Studio.app/Contents/sdk/default';
const ts = require(path.join(sdk, 'openharmony/ets/build-tools/ets-loader/node_modules/typescript'));

function load(name, modules) {
  const source = fs.readFileSync(path.join(__dirname, '../ets/entryability', name + '.ets'), 'utf8');
  const { outputText } = ts.transpileModule(source, {
    compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 }
  });
  const api = {};
  new Function('exports', 'require', outputText)(api, id => modules[id]);
  return api;
}

test('foreground restores presentation, background cancels frames and reconnects the focused keyboard on resume', async () => {
  const states = [];
  const events = new Map();
  const sessions = [];
  const ime = {
    attach: async () => { sessions.push('attach'); },
    detach: async () => { sessions.push('detach'); },
    on: (name, handler) => events.set(name, handler),
    off: name => events.delete(name)
  };
  let dispatch;
  const edits = [];
  const bridge = {
    init: (_width, _height, _density, callback) => { dispatch = callback; return true; },
    setLifecycle: state => states.push(state),
    cursor: (before, length) => before ? 'X'.slice(-length) : '',
    commit: text => edits.push(text),
    edit: (op, count) => edits.push([op, count])
  };
  const { default: Entry } = load('EntryAbility', {
    '@kit.AbilityKit': { UIAbility: class {} },
    '@kit.ArkUI': { display: { getDefaultDisplaySync: () => ({ densityPixels: 2 }) } },
    '@ohos.inputMethod': { default: { getController: () => ime } },
    'libawaui_ohos_bridge.so': { default: bridge }
  });
  const entry = new Entry();
  entry.onWindowStageCreate({
    getMainWindowSync: () => ({ getWindowProperties: () => ({ windowRect: { width: 800, height: 1600 } }) }),
    loadContent: () => {}
  });
  entry.onForeground();
  dispatch(-1, 0, 0, '');
  await entry.imeQueue;
  assert.equal(events.get('getLeftTextOfCursor')(1), 'X');
  assert.equal(events.get('getRightTextOfCursor')(1), '');
  events.get('deleteLeft')(1);
  events.get('insertText')('Xbox');
  assert.deepEqual(edits, [[-1, 1], 'Xbox']);

  entry.onBackground();
  await entry.imeQueue;
  assert.equal(events.size, 0);
  entry.onForeground();
  await entry.imeQueue;
  assert.ok(events.has('insertText'));
  assert.deepEqual(states, [4, 1, 3, 4, 1]);

  // A quick resume can occur while an earlier keyboard operation is still in flight.
  entry.onBackground();
  entry.onForeground();
  await entry.imeQueue;
  assert.deepEqual(sessions, ['attach', 'detach', 'attach', 'detach', 'attach']);
});

test('keyboard avoids only the overlap with the outer surface container', () => {
  const insets = [];
  const listeners = new Map();
  const area = {
    leftRect: { width: 1 }, topRect: { height: 24 }, rightRect: { width: 2 }, bottomRect: { height: 10 }
  };
  const ui = {
    setKeyboardAvoidMode: mode => assert.equal(mode, 'none'),
    getComponentUtils: () => ({
      getRectangleById: id => {
        assert.equal(id, 'octopusRoot');
        return { windowOffset: { y: 20 }, size: { height: 1540 } };
      }
    })
  };
  const { default: Entry } = load('EntryAbility', {
    '@kit.AbilityKit': { UIAbility: class {} },
    '@kit.ArkUI': { KeyboardAvoidMode: { NONE: 'none' }, window: { AvoidAreaType: {} } },
    '@ohos.inputMethod': { default: { getController: () => ({}) } },
    'libawaui_ohos_bridge.so': { default: { safeArea: (...args) => insets.push(args) } }
  });
  const entry = new Entry();
  entry.initialized = true;
  entry.observeInsets({
    getUIContext: () => ui,
    getWindowAvoidArea: () => area,
    getWindowProperties: () => ({ windowRect: { height: 1600 } }),
    on: (name, callback) => listeners.set(name, callback)
  });
  listeners.get('keyboardHeightChange')(640);
  listeners.get('keyboardHeightChange')(0);
  assert.deepEqual(insets, [[1, 24, 2, 10, 0], [1, 24, 2, 10, 600], [1, 24, 2, 10, 0]]);
});
