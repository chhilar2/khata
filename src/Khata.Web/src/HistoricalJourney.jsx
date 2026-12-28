import React, { useEffect, useRef, useState } from 'react';

const emptyFields = { name: '', description: '', gigStartDate: '', effectiveDate: '', payout: '', annualRatePercent: '', compounding: 'annually' };
const frequencies = { annually: 'Annual compounding', quarterly: 'Quarterly compounding', monthly: 'Monthly compounding', daily: 'Daily compounding', simple: 'Simple interest' };
const decimal = /^\d+(?:\.\d{1,2})?$/;
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const id = /^[0-9a-f]{32}$/i;

function displayAmount(value) {
  if (!decimal.test(value ?? '')) return 'Not set';
  const [whole, fraction = ''] = value.split('.');
  return `$${whole.replace(/\B(?=(\d{3})+(?!\d))/g, ',')}.${fraction.padEnd(2, '0')}`;
}

function displayDate(value) {
  if (!value) return 'Not set';
  const date = new Date(`${value}T00:00:00Z`);
  return Number.isNaN(date.getTime()) ? 'Not set' : new Intl.DateTimeFormat('en-US', {
    month: 'short', day: 'numeric', year: 'numeric', timeZone: 'UTC',
  }).format(date);
}

function validDate(value) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value) || value < '0001-01-01') return false;
  const parsed = new Date(`${value}T00:00:00Z`);
  return !Number.isNaN(parsed.getTime()) && parsed.toISOString().slice(0, 10) === value;
}

function validate(fields) {
  if (!fields.name.trim() || fields.name.trim().length > 100 || /[\x00-\x1f\x7f-\x9f]/.test(fields.name))
    return 'Enter a gig name of up to 100 characters without control characters.';
  if (fields.description.length > 1000 || /[\x00-\x1f\x7f-\x9f]/.test(fields.description))
    return 'Notes must be no more than 1,000 characters and cannot contain control characters.';
  if (!validDate(fields.gigStartDate) || !validDate(fields.effectiveDate))
    return 'Enter valid gig start and payout dates.';
  if (fields.gigStartDate > fields.effectiveDate || fields.effectiveDate > new Date().toISOString().slice(0, 10))
    return 'The gig must start on or before the payout date, and the payout date cannot be in the future (UTC).';
  if (!decimal.test(fields.payout)) return 'Enter a positive payout with no more than two decimal places.';
  const [whole, fraction = ''] = fields.payout.split('.');
  const cents = BigInt(whole) * 100n + BigInt(fraction.padEnd(2, '0'));
  if (cents <= 0n || cents > 9007199254740991n) return 'Enter a payout within the supported range.';
  if (!decimal.test(fields.annualRatePercent) || Number(fields.annualRatePercent) > 100)
    return 'Enter an annual rate from 0 to 100 with no more than two decimal places.';
  if (!Object.hasOwn(frequencies, fields.compounding)) return 'Select an interest calculation.';
  return '';
}

function readPending(key) {
  try {
    const text = sessionStorage.getItem(key);
    if (text === null) return { request: null, error: '' };
    const request = JSON.parse(text);
    if (!request || !['create', 'undo'].includes(request.type) || !uuid.test(request.key) ||
        typeof request.version !== 'string' || !request.version ||
        (request.type === 'create' && typeof request.body !== 'string') ||
        (request.type === 'undo' && !id.test(request.journeyId)))
      return { request: null, error: 'The saved recovery information is invalid. Inspect your investments and activity before clearing it.' };
    return { request, error: '' };
  } catch {
    return { request: null, error: 'Recovery information could not be read. Inspect your investments and activity before clearing it.' };
  }
}

function Summary({ fields }) {
  return (
    <dl className="journey-summary">
      <div><dt>Gig</dt><dd>{fields.name.trim() || 'Not set'}</dd></div>
      <div><dt>Gig started</dt><dd>{displayDate(fields.gigStartDate)}</dd></div>
      <div><dt>Payout &amp; investment date</dt><dd>{displayDate(fields.effectiveDate)}</dd></div>
      <div><dt>Amount invested</dt><dd>{displayAmount(fields.payout)}</dd></div>
      <div><dt>Investment terms</dt><dd>{fields.annualRatePercent ? `${fields.annualRatePercent}% · ${frequencies[fields.compounding]}` : 'Not set'}</dd></div>
    </dl>
  );
}

function CashEffect({ payout }) {
  const amount = displayAmount(payout);
  return <>
    <div className="journey-cash">
      <div><span>Gig payout</span><strong>{amount === 'Not set' ? amount : `+${amount}`}</strong></div>
      <div><span>Invested in full</span><strong>{amount === 'Not set' ? amount : `−${amount}`}</strong></div>
    </div>
    <p className="story-small story-muted">Both events share the same date and together change current cash by $0.00.</p>
  </>;
}

export default function HistoricalJourney({ balance, session, onChanged, children }) {
  const storageKey = `khata:historical-journey:${session.userId}:${balance.id}`;
  const [recovery, setRecovery] = useState(() => readPending(storageKey));
  const [fields, setFields] = useState(emptyFields);
  const [selected, setSelected] = useState(null);
  const [mode, setMode] = useState('idle');
  const [error, setError] = useState('');
  const [saving, setSaving] = useState(false);
  const [needsRefresh, setNeedsRefresh] = useState(false);
  const [confirmDiscard, setConfirmDiscard] = useState(false);
  const inFlight = useRef(false);
  const workflow = useRef(null);
  const enabled = balance.financialWritesEnabled === true && balance.historicalJourneyEnabled === true && balance.currency === 'USD';
  const blocked = saving || Boolean(recovery.request || recovery.error) || mode !== 'idle' || needsRefresh;
  const endpoint = `/api/balances/${encodeURIComponent(balance.id)}/historical-journeys`;

  useEffect(() => {
    workflow.current?.querySelector('[data-journey-heading]')?.focus();
  }, [mode, Boolean(recovery.request), Boolean(recovery.error)]);

  useEffect(() => {
    let active = true;
    async function loadServerRecovery() {
      try {
        const response = await fetch(`${endpoint}/recovery`, { cache: 'no-store' });
        if (!active || response.status === 401) {
          if (response.status === 401) window.location.replace('/');
          return;
        }
        if (response.status !== 200) return;
        const result = await response.json();
        if (!uuid.test(result.requestId) || !['create', 'undo'].includes(result.operation) ||
            typeof result.version !== 'string' || !result.version ||
            (result.operation === 'create' && typeof result.body !== 'string') ||
            (result.operation === 'undo' && !id.test(result.journeyId))) return;
        if (result.completed) {
          await fetch(`${endpoint}/recovery/${encodeURIComponent(result.requestId)}/acknowledge`, {
            method: 'POST',
            headers: { 'X-CSRF-Token': session.csrfToken },
          });
          sessionStorage.removeItem(storageKey);
          setRecovery({ request: null, error: '' });
          return;
        }
        const serverRequest = {
          type: result.operation,
          key: result.requestId,
          version: result.version,
          ...(result.operation === 'create'
            ? { body: result.body }
            : { journeyId: result.journeyId }),
        };
        sessionStorage.setItem(storageKey, JSON.stringify(serverRequest));
        setRecovery({ request: serverRequest, error: '' });
      } catch {
        // Keep the exact tab-local recovery request when server recovery is unavailable.
      }
    }
    if (enabled) loadServerRecovery();
    return () => { active = false; };
  }, [balance.id, enabled, storageKey, endpoint]);

  function start() {
    if (!enabled || blocked) return;
    setFields(emptyFields);
    setSelected(null);
    setError('');
    setMode('form');
  }

  function remove(journey) {
    if (!enabled || blocked) return;
    if (!id.test(journey.id) || !id.test(journey.resourceId)) {
      setError('The linked journey details are invalid. Reload activity before attempting removal.');
      setNeedsRefresh(true);
      return;
    }
    setSelected(journey);
    setError('');
    setMode('remove');
  }

  function review(event) {
    event.preventDefault();
    const message = validate(fields);
    setError(message);
    if (!message) setMode('review');
  }

  async function refresh() {
    if (inFlight.current) return;
    inFlight.current = true;
    setSaving(true);
    try {
      await onChanged();
      if (mode === 'failure' && selected) {
        const collection = selected.type === 'gig' ? 'gigs' : 'investments';
        const response = await fetch(`/api/balances/${encodeURIComponent(balance.id)}/${collection}/${encodeURIComponent(selected.resourceId)}`, { cache: 'no-store' });
        if (response.status === 401) {
          window.location.replace('/');
          return;
        }
        if (response.status === 404) {
          setSelected(null);
          setMode('idle');
          setNeedsRefresh(false);
          setError('The selected journey is no longer available. Check the refreshed activity before continuing.');
          return;
        }
        if (!response.ok) throw new Error('Unable to reload journey');
        const item = await response.json();
        if (item.journeyId !== selected.id) {
          setSelected(null);
          setMode('idle');
          setNeedsRefresh(false);
          setError('The selected journey has changed. Check the refreshed activity before continuing.');
          return;
        }
        const current = selected.type === 'gig'
          ? { ...selected, name: item.name, amount: item.payout, date: item.completedOn }
          : { ...selected, amount: item.principal, date: item.fundedOn, rate: item.terms?.annualRatePercent, compounding: item.terms?.compounding };
        if (!decimal.test(current.amount ?? '') || !validDate(current.date ?? '') ||
            (current.type === 'gig' && typeof current.name !== 'string') ||
            (current.type === 'investment' && (!decimal.test(current.rate ?? '') || !Object.hasOwn(frequencies, current.compounding))))
          throw new Error('Invalid journey details');
        setSelected(current);
      }
      setNeedsRefresh(false);
      setError(mode === 'failure' ? 'The latest balance was loaded. Review the details before confirming again.' : '');
    } catch {
      setNeedsRefresh(true);
      setError('Unable to reload the balance and activity. Retry before making another change.');
    } finally {
      inFlight.current = false;
      setSaving(false);
    }
  }

  async function submit(existing) {
    if (inFlight.current || !enabled || needsRefresh || recovery.error) return;
    if (!existing && (typeof balance.version !== 'string' || !balance.version.trim())) {
      setError('The balance version is unavailable. Reload before trying again.');
      setNeedsRefresh(true);
      setMode('failure');
      return;
    }
    inFlight.current = true;
    setSaving(true);
    setError('');
    let request = existing;
    try {
      if (!request) {
        request = {
          type: mode === 'remove' ? 'undo' : 'create',
          key: crypto.randomUUID(),
          version: balance.version,
          ...(mode === 'remove'
            ? { journeyId: selected.id }
            : { body: JSON.stringify({ ...fields, description: fields.description.trim() || null }) }),
        };
        sessionStorage.setItem(storageKey, JSON.stringify(request));
        setRecovery({ request, error: '' });
      }
    } catch {
      setError('Unable to preserve this request for a safe retry. Nothing was sent; check browser storage and try again.');
      inFlight.current = false;
      setSaving(false);
      return;
    }

    try {
      const response = await fetch(request.type === 'create' ? endpoint : `${endpoint}/${encodeURIComponent(request.journeyId)}`, {
        method: request.type === 'create' ? 'POST' : 'DELETE',
        headers: {
          ...(request.type === 'create' ? { 'Content-Type': 'application/json' } : {}),
          'X-CSRF-Token': session.csrfToken, 'If-Match': request.version, 'Idempotency-Key': request.key,
        },
        ...(request.type === 'create' ? { body: request.body } : {}),
      });
      if (response.status === 401) {
        window.location.replace('/');
        return;
      }
      if ((request.type === 'create' && (response.status === 201 || response.status === 200)) ||
          (request.type === 'undo' && response.status === 200)) {
        const result = await response.json();
        if (request.type === 'create' ? !id.test(result.id) : result.journeyId !== request.journeyId)
          throw new Error('Invalid confirmation');
        try {
          await fetch(`${endpoint}/recovery/${encodeURIComponent(request.key)}/acknowledge`, {
            method: 'POST',
            headers: { 'X-CSRF-Token': session.csrfToken },
          });
        } catch {
          // The slot remains completed on the server and can be acknowledged later.
        }
        sessionStorage.removeItem(storageKey);
        setRecovery({ request: null, error: '' });
        setMode(request.type === 'create' ? 'created' : 'removed');
        try {
          await onChanged();
        } catch {
          setNeedsRefresh(true);
          setError('The change succeeded, but the latest balance and activity could not be loaded. Reload before making another change.');
        }
      } else if (response.status >= 400 && response.status < 500 && !existing) {
        let detail = '';
        try {
          const result = await response.json();
          if (typeof result.error === 'string') detail = result.error;
        } catch {
          detail = '';
        }
        setNeedsRefresh(response.status !== 400);
        setMode('failure');
        setError(detail || (response.status === 400 ? 'The journey details were not accepted.' :
          'The change was not accepted. Reload the latest balance and check the journey before trying again.'));
      } else {
        setMode('unknown');
        setError(`The outcome could not be confirmed${response.status ? ` (HTTP ${response.status})` : ''}. Retry the same request or inspect activity before clearing recovery.`);
      }
    } catch {
      setMode('unknown');
      setError('The outcome could not be confirmed. Retry the same request or inspect activity before clearing recovery.');
    } finally {
      inFlight.current = false;
      setSaving(false);
    }
  }

  async function discardRecovery() {
    if (inFlight.current) return;
    inFlight.current = true;
    setSaving(true);
    try {
      if (recovery.request) {
        const response = await fetch(`${endpoint}/recovery/${encodeURIComponent(recovery.request.key)}`, {
          method: 'DELETE',
          headers: { 'X-CSRF-Token': session.csrfToken },
        });
        if (response.status === 401) {
          window.location.replace('/');
          return;
        }
        if (response.status === 409) {
          setError('This request already completed or changed. Reload activity before clearing recovery.');
          return;
        }
        if (response.status !== 200 && response.status !== 404) {
          setError('Unable to discard the server recovery request. Try again.');
          return;
        }
      }
      sessionStorage.removeItem(storageKey);
      setRecovery({ request: null, error: '' });
      setConfirmDiscard(false);
      setMode('idle');
      setNeedsRefresh(true);
      setError('Recovery was cleared. Reload and inspect the latest activity before making another change.');
    } catch {
      setError('Recovery information could not be cleared. Check browser storage and try again.');
    } finally {
      inFlight.current = false;
      setSaving(false);
    }
  }

  const change = event => setFields(current => ({ ...current, [event.target.name]: event.target.value }));
  const recoveryVisible = recovery.request || recovery.error;
  return <>
    <div ref={workflow}>
    {recoveryVisible ? <section className="story-panel journey-workflow" aria-labelledby="journey-recovery-title">
      <p className="story-eyebrow">RECOVERY</p><h2 id="journey-recovery-title" tabIndex={-1} data-journey-heading>A previous request needs attention</h2>
      <p className="story-small">The {recovery.request?.type === 'undo' ? 'removal' : 'recording'} may have succeeded. Do not start a new request until you have checked its outcome.</p>
      {recovery.request?.type === 'create' && <p className="story-small story-muted">The exact recording request is kept in this tab for a safe retry.</p>}
      {!enabled && <p className="notice" role="alert">Historical journey actions are unavailable. Recovery is retained in this tab until actions are enabled again.</p>}
      {error && <p className="notice" role="alert">{error}</p>}
      {recovery.error && <p className="notice" role="alert">{recovery.error}</p>}
      <div className="actions">
        {recovery.request && <button className="button" type="button" disabled={saving || !enabled || needsRefresh}
          onClick={() => submit(recovery.request)}>{saving ? 'Checking...' : 'Retry the same request'}</button>}
        {!confirmDiscard && <button className="button button-outline" type="button" disabled={saving}
          onClick={() => setConfirmDiscard(true)}>Clear recovery</button>}
      </div>
      {confirmDiscard && <div className="story-note"><strong>Inspect the investments, gigs and activity first.</strong>
        <p>Clearing recovery loses the safe retry. The original request may already have succeeded; a new recording could duplicate it.</p>
        <div className="actions"><button className="button button-danger" type="button" onClick={discardRecovery}>I checked; clear recovery</button>
          <button className="button button-outline" type="button" onClick={() => setConfirmDiscard(false)}>Keep recovery</button></div></div>}
    </section> : mode === 'form' || mode === 'review' ? (
      <section className="journey-workflow" aria-labelledby="journey-title">
        <p className="story-eyebrow">RECORD A PAST JOURNEY</p>
        <h2 id="journey-title" tabIndex={-1} data-journey-heading>{mode === 'form' ? 'Put the whole story together.' : 'Review the journey.'}</h2>
        <p className="story-muted">{mode === 'form' ? 'Enter the gig and investment details. Your summary updates as you type.' : 'Confirm the historical details before recording.'}</p>
        <div className="journey-layout">
          {mode === 'form' ? <form className="story-panel" onSubmit={review} noValidate>
            <h2>Gig and payout</h2>
            <div className="journey-fields">
              <div className="field journey-full"><label htmlFor="journey-name">What was the gig?</label><input id="journey-name" name="name" value={fields.name} onChange={change} maxLength={100} required /></div>
              <div className="field"><label htmlFor="journey-start">Gig start date</label><input id="journey-start" name="gigStartDate" type="date" value={fields.gigStartDate} onChange={change} required /></div>
              <div className="field"><label htmlFor="journey-date">Payout &amp; investment date</label><input id="journey-date" name="effectiveDate" type="date" value={fields.effectiveDate} onChange={change} required /><span className="field-hint">The payout and investment happened on this same date.</span></div>
              <div className="field journey-full"><label htmlFor="journey-description">Notes (optional)</label><input id="journey-description" name="description" value={fields.description} onChange={change} maxLength={1000} /></div>
            </div>
            <h2 className="journey-subheading">Investment details</h2><p className="story-small story-muted">The entire payout was invested on the date above.</p>
            <div className="journey-fields">
              <div className="field"><label htmlFor="journey-payout">Gig payout invested (USD)</label><input id="journey-payout" name="payout" inputMode="decimal" maxLength={20} value={fields.payout} onChange={change} required /></div>
              <div className="field"><label htmlFor="journey-rate">Annual rate (%)</label><input id="journey-rate" name="annualRatePercent" inputMode="decimal" maxLength={6} value={fields.annualRatePercent} onChange={change} required /></div>
              <div className="field journey-full"><label htmlFor="journey-compounding">Interest calculation</label><select id="journey-compounding" name="compounding" value={fields.compounding} onChange={change}>{Object.entries(frequencies).map(([value, name]) => <option value={value} key={value}>{name}</option>)}</select></div>
            </div>
            {error && <p className="notice" role="alert">{error}</p>}
            <div className="actions journey-actions"><button className="button" type="submit">Review journey</button><button className="button button-outline" type="button" onClick={() => setMode('idle')}>Cancel</button></div>
          </form> : <div className="story-panel"><h2>Confirm your details</h2><Summary fields={fields} />
            {fields.description.trim() && <p className="story-small"><strong>Notes:</strong> {fields.description}</p>}
            <h2 className="journey-subheading">What happens to cash?</h2><CashEffect payout={fields.payout} />
            <p className="story-small story-muted">These are virtual records, not real money. You can remove the entire journey later if it is incorrect.</p>
            <p className="story-small story-muted">Recording a journey requires cash history with no negative balances, even if current cash is nonnegative.</p>
            {error && <p className="notice" role="alert">{error}</p>}
            <div className="actions journey-actions"><button className="button" type="button" disabled={saving || !enabled} onClick={() => submit(null)}>{saving ? 'Recording...' : 'Record journey'}</button>
              <button className="button button-outline" type="button" disabled={saving} onClick={() => setMode('form')}>Edit details</button>
              <button className="button button-outline" type="button" disabled={saving} onClick={() => setMode('idle')}>Cancel</button></div>
          </div>}
          {mode === 'form' && <aside className="story-panel journey-preview"><p className="story-eyebrow">LIVE PREVIEW</p><h2>Your journey</h2><Summary fields={fields} /><CashEffect payout={fields.payout} /><p className="story-small story-muted">Nothing is recorded until you review and confirm.</p></aside>}
        </div>
      </section>
    ) : mode === 'remove' ? <section className="story-panel journey-workflow" aria-labelledby="journey-remove-title">
      <p className="story-eyebrow">REMOVE HISTORICAL JOURNEY</p><h2 id="journey-remove-title" tabIndex={-1} data-journey-heading>Remove this whole journey?</h2>
      <p className="story-note">This removes the gig, payout, investment and funding entry from normal views. An audit record is retained.</p>
      <p className="story-small story-muted">Removal requires cash history with no negative balances, even if current cash is nonnegative.</p>
      <dl className="journey-summary">
        {selected.name && <div><dt>Gig</dt><dd>{selected.name}</dd></div>}
        <div><dt>Payout &amp; investment date</dt><dd>{displayDate(selected.date)}</dd></div>
        <div><dt>Amount invested</dt><dd>{displayAmount(selected.amount)}</dd></div>
        {selected.rate != null && <div><dt>Investment terms</dt><dd>{selected.rate}% · {frequencies[selected.compounding] || selected.compounding}</dd></div>}
      </dl>
      <p className="story-small">The payout and investment offset each other, so current cash remains unchanged. Removal can be blocked if the records have dependent activity or cash history is inconsistent.</p>
      {error && <p className="notice" role="alert">{error}</p>}
      <div className="actions"><button className="button button-danger" type="button" disabled={saving || !enabled} onClick={() => submit(null)}>{saving ? 'Removing...' : 'Remove entire journey'}</button>
        <button className="button button-outline" type="button" disabled={saving} onClick={() => setMode('idle')}>Keep journey</button></div>
    </section> : mode === 'created' || mode === 'removed' ? <section className="story-panel journey-workflow" role="status">
      <h2 tabIndex={-1} data-journey-heading>{mode === 'created' ? 'Journey recorded.' : 'Journey removed.'}</h2>
      <p className="story-small">{mode === 'created' ? 'The gig, payout and investment were recorded together.' : 'The linked records were removed from normal views; an audit record is retained.'} Current cash is unchanged.</p>
      <button className="button button-outline" type="button" onClick={() => setMode('idle')}>Done</button>
    </section> : mode === 'failure' ? <section className="story-panel journey-workflow" role="alert">
      <h2 tabIndex={-1} data-journey-heading>The journey was not changed.</h2>{!needsRefresh && <p>{error}</p>}
      {!needsRefresh && <div className="actions"><button className="button button-outline" type="button" onClick={() => { setError(''); setMode(selected ? 'remove' : 'form'); }}>Review details</button>
        <button className="button button-outline" type="button" onClick={() => setMode('idle')}>Close</button></div>}
    </section> : null}
    {needsRefresh && !recoveryVisible && <div className="notice journey-workflow" role="alert"><p>{error || 'Reload the latest balance before making another change.'}</p>
      <button className="button button-outline" type="button" disabled={saving} onClick={refresh}>{saving ? 'Reloading...' : 'Reload balance and activity'}</button>
      {mode === 'failure' && !saving && <p>After reloading, review the details and confirm again.</p>}</div>}
    {mode === 'idle' && error && !needsRefresh && <div className="notice journey-workflow" role="alert"><p>{error}</p>
      <button className="story-link" type="button" onClick={() => setError('')}>Dismiss</button></div>}
    </div>
    {children({ enabled, blocked, start, remove })}
  </>;
}
