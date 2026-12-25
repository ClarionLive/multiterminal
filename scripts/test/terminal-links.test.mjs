// terminal-links.test.mjs: a clicked link in a terminal pane reaches the host, whichever kind it is.
//
// Runs the REAL inline script from Terminal/terminal.html in a node:vm sandbox with xterm.js, the DOM
// and the WebView2 bridge stubbed, captures the two link handlers the page gives xterm, and calls them.
// NOT covered: xterm deciding which handler a click goes to, and the host opening the browser.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import vm from 'node:vm';

const here = path.dirname(fileURLToPath(import.meta.url));
const HTML_PATH = path.join(here, '..', '..', 'Terminal', 'terminal.html');
const URL_UNDER_TEST = 'https://example.com/issues/1509#issuecomment-1';

function boot(confirmAnswer) {
  const sent = [];
  const asked = [];
  let options = null;
  let addonHandler = null;
  let domReady = null;
  let windowsOpened = 0;

  class Terminal {
    constructor(o) {
      options = o;
      this.cols = 80;
      this.rows = 24;
      this.options = {};
      this.unicode = {};
      this.parser = { registerOscHandler() {} };
    }
    loadAddon() {}
    open() {}
    attachCustomKeyEventHandler() {}
    onData() {}
    onResize() {}
    onTitleChange() {}
    focus() {}
  }
  class Stub { fit() {} proposeDimensions() { return { cols: 80, rows: 24 }; } }
  class WebLinksAddon { constructor(handler) { addonHandler = handler; } }
  class WebglStub { onContextLoss() {} dispose() {} }

  const container = { addEventListener() {}, getBoundingClientRect: () => ({ left: 0, top: 0, width: 800, height: 480 }) };
  const confirm = (text) => { asked.push(text); return confirmAnswer; };
  const open = () => { windowsOpened++; return null; };
  const win = {
    addEventListener() {},
    confirm,
    open,
    chrome: {
      webview: {
        postMessage: (m) => sent.push(JSON.parse(JSON.stringify(m))),
        addEventListener() {},
      },
    },
  };

  const html = readFileSync(HTML_PATH, 'utf8');
  const scripts = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].map((m) => m[1]);
  assert.equal(scripts.length, 1, 'expected exactly one inline <script> in terminal.html');

  const context = {
    window: win,
    confirm,
    open,
    document: {
      readyState: 'loading',
      body: { style: {} },
      getElementById: (id) => (id === 'terminal-container' ? container : null),
      querySelector: () => null,
      addEventListener: (type, fn) => { if (type === 'DOMContentLoaded') domReady = fn; },
    },
    Terminal,
    FitAddon: { FitAddon: Stub },
    WebLinksAddon: { WebLinksAddon },
    Unicode11Addon: { Unicode11Addon: Stub },
    WebglAddon: { WebglAddon: WebglStub },
    ResizeObserver: class { observe() {} },
    setInterval: () => 0,
    setTimeout: () => 0,
    clearTimeout: () => {},
    performance: { now: () => 1000 },
    console,
    URL, btoa, atob, TextEncoder, TextDecoder, Uint8Array, Math, Date,
  };
  vm.createContext(context);
  vm.runInContext(scripts[0], context, { filename: 'terminal.html' });
  assert.ok(domReady, 'page registered no DOMContentLoaded handler');
  domReady();

  return {
    asked,
    options,
    addonHandler,
    links: () => sent.filter((m) => m.type === 'openLink'),
    windowsOpened: () => windowsOpened,
  };
}

const click = () => ({ preventDefault() {} });

test('a link the program marks itself (OSC 8) is sent to the host after OK, with no pop-up', () => {
  const page = boot(true);
  assert.equal(typeof page.options.linkHandler?.activate, 'function', 'without a linkHandler xterm opens about:blank');
  page.options.linkHandler.activate(click(), URL_UNDER_TEST, {});
  assert.equal(page.asked.length, 1);
  assert.ok(page.asked[0].includes(URL_UNDER_TEST), 'the question must show the real address');
  assert.deepEqual(page.links(), [{ type: 'openLink', url: URL_UNDER_TEST }]);
  assert.equal(page.windowsOpened(), 0);
});

test('Cancel on a marked link opens nothing', () => {
  const page = boot(false);
  page.options.linkHandler.activate(click(), URL_UNDER_TEST, {});
  assert.equal(page.asked.length, 1);
  assert.deepEqual(page.links(), []);
  assert.equal(page.windowsOpened(), 0);
});

test('the question names the real site first, however the address is dressed up', () => {
  const cases = [
    ['https://github.com@evil.example/login', 'evil.example'],
    ['https://github.com-' + 'a'.repeat(5000) + '@evil.example/', 'evil.example'],
    ['https://g\u0456thub.com/x', 'xn--gthub-n2e.com'], // Cyrillic i
    ['https://example.com/\u202Egpj.exe', 'example.com'], // right-to-left override
  ];
  for (const [address, site] of cases) {
    const page = boot(true);
    page.options.linkHandler.activate(click(), address, {});
    const question = page.asked[0];
    assert.equal(question.split('\n').find((l) => l.startsWith('Site: ')), 'Site: ' + site);
    assert.ok(question.length < 500, 'a long address must be cut short');
    assert.match(question, /^[\n\x20-\x7e]*$/, 'look-alike and direction-changing characters must not be shown raw');
    assert.equal(new URL(page.links()[0].url).host, site, 'the address opened must be the site shown');
  }
});

test('a marked link that is not a web address asks nothing and opens nothing', () => {
  for (const address of ['file:///C:/Windows/System32/calc.exe', 'javascript:alert(1)', 'not an address', '']) {
    const page = boot(true);
    page.options.linkHandler.activate(click(), address, {});
    assert.equal(page.asked.length, 0, address);
    assert.deepEqual(page.links(), []);
  }
});

test('an address found in plain text is sent to the host without a question', () => {
  const page = boot(false);
  page.addonHandler(click(), URL_UNDER_TEST);
  assert.equal(page.asked.length, 0);
  assert.deepEqual(page.links(), [{ type: 'openLink', url: URL_UNDER_TEST }]);
  assert.equal(page.windowsOpened(), 0);
});
