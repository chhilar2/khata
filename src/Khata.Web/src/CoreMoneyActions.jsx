import React, { useEffect, useRef, useState } from 'react';

const amountPattern = /^\d{1,16}(?:\.\d{1,2})?$/;
const frequencies = { annually: 'Annual compounding', quarterly: 'Quarterly compounding', monthly: 'Monthly compounding', daily: 'Daily compounding', simple: 'Simple interest' };

function cents(value) {
  if (!amountPattern.test(value)) return null;
  const [whole, fraction = ''] = value.split('.');
  const result = BigInt(whole) * 100n + BigInt(fraction.padEnd(2, '0'));
  return result > 0n && result <= 9007199254740991n ? result : null;
}

function readPending(key) {
  try {
    const saved = sessionStorage.getItem(key);
    if (saved === null) return { request: null, error: '' };
    const request = JSON.parse(saved);
    if (!request || !['gig-create', 'gig-complete', 'investment-create', 'investment-fund', 'cash-deposit', 'cash-withdrawal'].includes(request.kind) ||
        typeof request.key !== 'string' || typeof request.version !== 'string' ||
        typeof request.body !== 'string' || typeof request.path !== 'string' ||
        !request.path.startsWith('/api/balances/') || !['POST', 'PUT'].includes(request.method))
      throw new Error('Invalid recovery');
    return { request, error: '' };
  } catch {
    return { request: null, error: 'Saved request information could not be read. Inspect activity before clearing it.' };
  }
}

export default function CoreMoneyActions({ balance, session, onChanged, children }) {
  const storageKey = `khata:core-money:${session.userId}:${balance.id}`;
  const [pending, setPending] = useState(() => readPending(storageKey));
  const [mode, setMode] = useState('');
  const [fields, setFields] = useState({});
  const [selected, setSelected] = useState(null);
  const [message, setMessage] = useState('');
  const [busy, setBusy] = useState(false);
  const [confirmClear, setConfirmClear] = useState(false);
  const inFlight = useRef(false);
  const actionTitle = useRef(null);
  const enabled = balance.financialWritesEnabled === true && balance.currency === 'USD';
  const blocked = busy || Boolean(pending.request || pending.error) || Boolean(mode);
  const base = `/api/balances/${encodeURIComponent(balance.id)}`;

  useEffect(() => {
    if (mode === 'cash-deposit' || mode === 'cash-withdrawal') actionTitle.current?.focus();
  }, [mode]);

  function startGig() {
    setFields({ name: '', description: '', startDate: new Date().toISOString().slice(0, 10), payout: '', state: 'completed' });
    setMessage('');
    setMode('gig');
  }

  function startInvestment() {
    setFields({ annualRatePercent: '', compounding: 'annually' });
    setMessage('');
    setMode('investment');
  }

  function startFunding(investment) {
    setSelected(investment);
    setFields({ amount: '' });
    setMessage('');
    setMode('fund');
  }

  function startCash(operation) {
    setFields({ amount: '' });
    setMessage('');
    setMode(`cash-${operation}`);
  }

  async function send(request) {
    if (inFlight.current) return;
    inFlight.current = true;
    setBusy(true);
    setMessage('');
    try {
      const response = await fetch(request.path, {
        method: request.method,
        headers: {
          'Content-Type': 'application/json',
          'X-CSRF-Token': session.csrfToken,
          'If-Match': request.version,
          'Idempotency-Key': request.key,
        },
        body: request.body,
      });
      if (response.status === 401) {
        window.location.replace('/');
        return;
      }
      if (!response.ok) {
        let detail = '';
        try {
          const result = await response.json();
          if (typeof result.error === 'string') detail = result.error;
        } catch {
          // Some error responses have no JSON body.
        }
        setMessage(`${detail || `The request was not confirmed (HTTP ${response.status}).`} Retry the same request, or inspect activity before clearing it.`);
        return;
      }
      const result = await response.json();
      if ((request.kind === 'investment-fund' && result.destination?.id !== request.resourceId) ||
          (request.kind.startsWith('cash-') && (result.balanceId !== balance.id ||
            result.operation !== request.kind.slice(5))) ||
          (request.kind !== 'investment-fund' && typeof result.id !== 'string'))
        throw new Error('Invalid confirmation');
      sessionStorage.removeItem(storageKey);
      setPending({ request: null, error: '' });
      setMode('');
      setSelected(null);
      setMessage(request.kind === 'investment-create'
        ? 'Investment created, not funded. Choose “Fund investment” below to move cash into it.'
        : request.kind === 'investment-fund'
          ? 'Investment funded.'
          : request.kind === 'cash-deposit' ? 'Virtual cash deposited.'
            : request.kind === 'cash-withdrawal' ? 'Virtual cash withdrawn.'
              : request.kind === 'gig-complete' || JSON.parse(request.body).state === 'completed'
                ? 'Gig completed and payout added to cash.'
                : 'Gig saved.');
      try {
        await onChanged();
      } catch {
        setMessage('The change succeeded, but the latest balance could not be loaded. Reload this page before making another change.');
        setPending({ request: null, error: 'Reload the page to see the latest balance.' });
      }
    } catch {
      setMessage('The outcome could not be confirmed. Retry the same request or inspect activity before clearing it.');
    } finally {
      inFlight.current = false;
      setBusy(false);
    }
  }

  function begin(kind, path, method, version, body, resourceId) {
    if (!enabled || inFlight.current || pending.request || pending.error) return;
    const request = { kind, path, method, version, body: JSON.stringify(body), key: crypto.randomUUID(), resourceId };
    try {
      sessionStorage.setItem(storageKey, JSON.stringify(request));
      setPending({ request, error: '' });
    } catch {
      setMessage('Unable to save this request for a safe retry. Nothing was sent.');
      return;
    }
    send(request);
  }

  function submit(event) {
    event.preventDefault();
    if (mode === 'gig') {
      if (!fields.name.trim() || fields.name.trim().length > 100 || /[\x00-\x1f\x7f-\x9f]/.test(fields.name) ||
          fields.description.length > 1000 || /[\x00-\x1f\x7f-\x9f]/.test(fields.description) ||
          !fields.startDate || !cents(fields.payout)) {
        setMessage('Enter a gig name, start date and a positive payout with at most two decimal places.');
        return;
      }
      begin('gig-create', `${base}/gigs`, 'POST', balance.version, {
        name: fields.name, description: fields.description.trim() || null, startDate: fields.startDate,
        payout: fields.payout, state: fields.state,
      });
    } else if (mode === 'investment') {
      if (!/^\d{1,3}(?:\.\d{1,2})?$/.test(fields.annualRatePercent) ||
          Number(fields.annualRatePercent) > 100 || !Object.hasOwn(frequencies, fields.compounding)) {
        setMessage('Enter an annual rate from 0 to 100 with at most two decimal places.');
        return;
      }
      begin('investment-create', `${base}/investments`, 'POST', balance.version, {
        kind: 'fixed-rate', annualRatePercent: fields.annualRatePercent, compounding: fields.compounding,
      });
    } else if (mode === 'cash-deposit' || mode === 'cash-withdrawal') {
      const value = cents(fields.amount);
      if (!value) {
        setMessage('Enter a positive amount with at most two decimal places.');
        return;
      }
      if (mode === 'cash-withdrawal') {
        const available = cents(balance.cash);
        if (!available || value > available) {
          setMessage('Enter an amount no greater than the available cash.');
          return;
        }
      }
      begin(mode, `${base}/ledger`, 'POST', balance.version, {
        operation: mode === 'cash-deposit' ? 'deposit' : 'withdrawal', amount: fields.amount,
      });
    } else if (mode === 'fund') {
      const value = cents(fields.amount);
      const available = cents(balance.cash);
      if (!value || !available || value > available) {
        setMessage('Enter a positive amount no greater than the available cash.');
        return;
      }
      begin('investment-fund', `${base}/transition`, 'POST', balance.version, {
        source: 'cash', destination: selected.id, amount: fields.amount,
        sourceVersion: balance.version, destinationVersion: selected.version,
      }, selected.id);
    }
  }

  function completeGig(gig) {
    if (!enabled || blocked) return;
    setSelected(gig);
    setMessage('');
    setMode('complete');
  }

  async function clearPending() {
    try {
      sessionStorage.removeItem(storageKey);
      setPending({ request: null, error: '' });
      setConfirmClear(false);
      setMode('');
      setSelected(null);
      await onChanged();
      setMessage('Request cleared. Check the refreshed activity before trying again.');
    } catch {
      setPending({ request: null, error: 'Unable to clear recovery or reload the balance. Reload the page before continuing.' });
    }
  }

  const change = event => setFields(current => ({ ...current, [event.target.name]: event.target.value }));
  return <>
    {(pending.request || pending.error) ? <section className="story-panel" aria-labelledby="core-recovery-title">
      <h2 id="core-recovery-title">A money action needs attention</h2>
      <p>Check your gigs, investments and activity before clearing this request. It may have succeeded.</p>
      {message && <p className="notice" role="alert">{message}</p>}
      {pending.error && <p className="notice" role="alert">{pending.error}</p>}
      <div className="actions">
        {pending.request && <button className="button" type="button" disabled={busy || !enabled} onClick={() => send(pending.request)}>Retry same request</button>}
        {!confirmClear && <button className="button button-outline" type="button" disabled={busy} onClick={() => setConfirmClear(true)}>Clear request</button>}
      </div>
      {confirmClear && <div className="story-note"><p>Clearing loses the safe retry. A new request could duplicate the action.</p>
        <button className="button button-danger" type="button" disabled={busy} onClick={clearPending}>I checked; clear request</button>{' '}
        <button className="button button-outline" type="button" onClick={() => setConfirmClear(false)}>Keep request</button></div>}
    </section> : mode ? <section className="story-panel" aria-labelledby="core-action-title">
      <h2 id="core-action-title" ref={actionTitle} tabIndex={-1}>{mode === 'gig' ? 'Add a gig' : mode === 'complete' ? 'Complete this gig?' :
        mode === 'investment' ? 'Create a fixed-rate investment' : mode === 'fund' ? 'Fund investment' :
          mode === 'cash-deposit' ? 'Add virtual cash' : 'Withdraw virtual cash'}</h2>
      {mode === 'complete' ? <>
        <p>Complete {selected.name} and add its {selected.payout} USD payout to cash?</p>
        {message && <p className="notice" role="alert">{message}</p>}
        <div className="actions"><button className="button" type="button" disabled={busy} onClick={() => begin(
          'gig-complete', `${base}/gigs/${encodeURIComponent(selected.id)}`, 'PUT', selected.version,
          { name: selected.name, description: selected.description, startDate: selected.startDate, payout: selected.payout, state: 'completed' })}>Complete gig</button>
          <button className="button button-outline" type="button" onClick={() => setMode('')}>Cancel</button></div>
      </> : <form onSubmit={submit}>
        {mode === 'gig' && <>
          <div className="field"><label htmlFor="core-gig-name">Gig name</label><input id="core-gig-name" name="name" value={fields.name} onChange={change} maxLength={100} required /></div>
          <div className="field"><label htmlFor="core-gig-description">Notes (optional)</label><input id="core-gig-description" name="description" value={fields.description} onChange={change} maxLength={1000} /></div>
          <div className="field"><label htmlFor="core-gig-date">Start date</label><input id="core-gig-date" name="startDate" type="date" value={fields.startDate} onChange={change} required /></div>
          <div className="field"><label htmlFor="core-gig-payout">Payout (USD)</label><input id="core-gig-payout" name="payout" inputMode="decimal" value={fields.payout} onChange={change} required /></div>
          <div className="field"><label htmlFor="core-gig-state">Status</label><select id="core-gig-state" name="state" value={fields.state} onChange={change}>
            <option value="completed">Completed — add payout to cash</option><option value="planned">Planned — no payout yet</option>
          </select></div>
        </>}
        {mode === 'investment' && <>
          <p>First create the investment, then choose how much cash to fund it with.</p>
          <div className="field"><label htmlFor="core-rate">Annual rate (%)</label><input id="core-rate" name="annualRatePercent" inputMode="decimal" value={fields.annualRatePercent} onChange={change} required /></div>
          <div className="field"><label htmlFor="core-compounding">Interest calculation</label><select id="core-compounding" name="compounding" value={fields.compounding} onChange={change}>
            {Object.entries(frequencies).map(([value, name]) => <option value={value} key={value}>{name}</option>)}
          </select></div>
        </>}
        {mode === 'fund' && <>
          <p>Available virtual cash: {balance.cash} USD. Funding moves cash into this investment.</p>
          <div className="field"><label htmlFor="core-amount">Amount to invest (USD)</label><input id="core-amount" name="amount" inputMode="decimal" value={fields.amount} onChange={change} required /></div>
        </>}
        {(mode === 'cash-deposit' || mode === 'cash-withdrawal') && <>
          <p>Available virtual cash: {balance.cash} USD. This records a virtual {mode === 'cash-deposit' ? 'deposit' : 'withdrawal'}.</p>
          <div className="field"><label htmlFor="core-cash-amount">Amount (USD)</label><input id="core-cash-amount" name="amount" inputMode="decimal" value={fields.amount} onChange={change} required /></div>
        </>}
        {message && <p className="notice" role="alert">{message}</p>}
        <div className="actions"><button className="button" type="submit" disabled={busy}>{mode === 'gig' ? 'Save gig' :
          mode === 'investment' ? 'Create investment' : mode === 'fund' ? 'Fund investment' :
            mode === 'cash-deposit' ? 'Record deposit' : 'Record withdrawal'}</button>
          <button className="button button-outline" type="button" disabled={busy} onClick={() => setMode('')}>Cancel</button></div>
      </form>}
    </section> : message && <p className="notice" role="status">{message}</p>}
    {children({ enabled, blocked, startGig, startInvestment, startFunding, startCash, completeGig })}
  </>;
}
