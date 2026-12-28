import assert from 'node:assert/strict';
import { after, before, beforeEach, test } from 'node:test';
import { JSDOM } from 'jsdom';
import { createServer } from 'vite';

let dom;
let vite;
let React;
let createRoot;
let CoreMoneyActions;
let root;
let requests;
let refreshes;

const balance = {
  id: 'balance-one',
  cash: '12.00',
  currency: 'USD',
  version: '"v1"',
  financialWritesEnabled: true,
};
const session = { userId: 'parent', csrfToken: 'csrf' };
const storageKey = 'khata:core-money:parent:balance-one';

before(async () => {
  dom = new JSDOM('<div id="root"></div>', { url: 'http://localhost/' });
  globalThis.window = dom.window;
  globalThis.document = dom.window.document;
  globalThis.sessionStorage = dom.window.sessionStorage;
  globalThis.IS_REACT_ACT_ENVIRONMENT = true;
  React = await import('react');
  ({ createRoot } = await import('react-dom/client'));
  vite = await createServer({ server: { middlewareMode: true }, appType: 'custom' });
  ({ default: CoreMoneyActions } = await vite.ssrLoadModule('/src/CoreMoneyActions.jsx'));
});

beforeEach(() => {
  sessionStorage.clear();
  requests = [];
  refreshes = 0;
  document.getElementById('root').replaceChildren();
  root = createRoot(document.getElementById('root'));
});

after(async () => {
  await vite.close();
  dom.window.close();
});

async function render(currentBalance = balance) {
  await React.act(async () => root.render(React.createElement(CoreMoneyActions, {
    balance: currentBalance,
    session,
    onChanged: async () => { refreshes++; },
  }, controls => React.createElement('div', null,
    React.createElement('button', { disabled: !controls.enabled || controls.blocked, onClick: () => controls.startCash('deposit') }, 'Add cash'),
    React.createElement('button', { disabled: !controls.enabled || controls.blocked, onClick: () => controls.startCash('withdrawal') }, 'Withdraw cash')))));
}

async function click(text) {
  const button = [...document.querySelectorAll('button')].find(item => item.textContent === text);
  assert.ok(button, `Missing button: ${text}`);
  await React.act(async () => button.click());
}

async function amount(value) {
  const input = document.querySelector('#core-cash-amount');
  assert.ok(input);
  await React.act(async () => {
    Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set.call(input, value);
    input.dispatchEvent(new window.Event('input', { bubbles: true }));
  });
}

async function submit() {
  await React.act(async () => document.querySelector('form').dispatchEvent(
    new window.Event('submit', { bubbles: true, cancelable: true })));
}

test('withdrawal rejects invalid and insufficient amounts before sending', async () => {
  globalThis.fetch = async (...args) => {
    requests.push(args);
    return { ok: true, json: async () => ({ id: 'entry', balanceId: balance.id, operation: 'withdrawal' }) };
  };
  await render();
  await click('Withdraw cash');
  assert.equal(document.activeElement.id, 'core-action-title');
  for (const value of ['0', '-1', '1.001', '12.01', '90071992547409.92']) {
    await amount(value);
    await submit();
    assert.ok(document.querySelector('[role="alert"]'));
    assert.equal(requests.length, 0);
  }
  await amount('12.00');
  await submit();
  assert.equal(requests.length, 1);
  assert.deepEqual(JSON.parse(requests[0][1].body), { operation: 'withdrawal', amount: '12.00' });
  assert.equal(refreshes, 1);
  assert.match(document.body.textContent, /Virtual cash withdrawn/);
  await React.act(async () => root.unmount());
});

test('uncertain deposit is retried with the identical request after reload', async () => {
  globalThis.fetch = async (...args) => {
    requests.push(args);
    if (requests.length === 1) throw new Error('Response lost');
    return { ok: true, json: async () => ({ id: 'entry', balanceId: balance.id, operation: 'deposit' }) };
  };
  await render();
  await click('Add cash');
  await amount('3.50');
  await submit();
  assert.match(document.body.textContent, /outcome could not be confirmed/i);
  assert.ok(sessionStorage.getItem(storageKey));
  assert.equal(refreshes, 0);

  await React.act(async () => root.unmount());
  root = createRoot(document.getElementById('root'));
  await render();
  await click('Retry same request');
  assert.equal(requests.length, 2);
  assert.equal(requests[0][0], '/api/balances/balance-one/ledger');
  assert.equal(requests[0][1].body, requests[1][1].body);
  assert.deepEqual(requests[0][1].headers, requests[1][1].headers);
  assert.equal(requests[0][1].headers['If-Match'], '"v1"');
  assert.equal(requests[0][1].headers['X-CSRF-Token'], 'csrf');
  assert.match(requests[0][1].headers['Idempotency-Key'], /^[\da-f-]{36}$/);
  assert.equal(sessionStorage.getItem(storageKey), null);
  assert.equal(refreshes, 1);
  assert.match(document.body.textContent, /Virtual cash deposited/);
  await React.act(async () => root.unmount());
});

test('withdrawals are blocked when available cash is zero or negative', async () => {
  globalThis.fetch = async (...args) => { requests.push(args); };
  for (const [index, cash] of ['0.00', '-3.00'].entries()) {
    if (index > 0) root = createRoot(document.getElementById('root'));
    await render({ ...balance, cash });
    await click('Withdraw cash');
    await amount('0.01');
    await submit();
    assert.match(document.body.textContent, /no greater than the available cash/);
    assert.equal(requests.length, 0);
    await React.act(async () => root.unmount());
  }
});

test('a server-side insufficient-cash response keeps the request for safe review', async () => {
  globalThis.fetch = async (...args) => {
    requests.push(args);
    return { ok: false, status: 409, json: async () => ({ error: 'Insufficient available cash.' }) };
  };
  await render();
  await click('Withdraw cash');
  await amount('2.00');
  await submit();
  assert.match(document.body.textContent, /Insufficient available cash/);
  assert.ok(sessionStorage.getItem(storageKey));
  assert.equal(refreshes, 0);
  assert.equal([...document.querySelectorAll('button')].find(item => item.textContent === 'Add cash').disabled, true);
  await React.act(async () => root.unmount());
});

test('an incorrect cash confirmation remains recoverable', async () => {
  globalThis.fetch = async (...args) => {
    requests.push(args);
    return { ok: true, json: async () => ({ id: 'entry', balanceId: balance.id, operation: 'withdrawal' }) };
  };
  await render();
  await click('Add cash');
  await amount('1.00');
  await submit();
  assert.match(document.body.textContent, /outcome could not be confirmed/i);
  assert.ok(sessionStorage.getItem(storageKey));
  assert.equal(refreshes, 0);
  await React.act(async () => root.unmount());
});
