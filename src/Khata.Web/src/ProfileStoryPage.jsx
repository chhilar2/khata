import React, { useEffect, useRef, useState } from 'react';
import HistoricalJourney from './HistoricalJourney';
import CoreMoneyActions from './CoreMoneyActions';

async function getJson(url, signal, chronological = false) {
  const response = await fetch(url, { cache: 'no-store', signal });
  if (response.status === 401) {
    window.location.replace('/');
    throw new Error('Session expired');
  }
  if (chronological && response.status === 409) {
    const body = await response.json();
    throw new Error(body.code === 'history-changed' ? 'history-changed' :
      body.code === 'history-invalid' ? 'history-invalid' : 'request-failed');
  }
  if (!response.ok) throw new Error(response.status === 404 ? 'not-found' : 'request-failed');
  return response.json();
}

function useResource(url) {
  const [state, setState] = useState({ status: 'loading', data: null });
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!url) return;
    const controller = new AbortController();
    setState({ status: 'loading', data: null });
    getJson(url, controller.signal)
      .then(data => setState({ status: 'ready', data }))
      .catch(error => {
        if (error.name !== 'AbortError') setState({ status: error.message === 'not-found' ? 'missing' : 'error', data: null });
      });
    return () => controller.abort();
  }, [url, attempt]);
  async function refresh() {
    const data = await getJson(url);
    setState({ status: 'ready', data });
    return data;
  }
  return { ...state, retry: () => setAttempt(value => value + 1), refresh };
}

function usePage(url, revision, chronological = false) {
  const [state, setState] = useState({ url, status: 'loading', items: [], token: null, failedToken: null, reason: null });
  const [attempt, setAttempt] = useState(0);
  const generation = useRef(0);
  useEffect(() => {
    if (!url) return;
    const controller = new AbortController();
    const currentGeneration = ++generation.current;
    setState({ url, status: 'loading', items: [], token: null, failedToken: null, reason: null });
    getPage(url, controller.signal, chronological)
      .then(page => {
        if (generation.current === currentGeneration)
          setState({ url, status: 'ready', items: page.items, token: page.continuationToken, failedToken: null, reason: null });
      })
      .catch(error => {
        if (error.name !== 'AbortError' && generation.current === currentGeneration)
          setState({ url, status: 'error', items: [], token: null, failedToken: null, reason: error.message });
      });
    return () => controller.abort();
  }, [url, attempt, revision, chronological]);

  async function loadMore(token) {
    const currentGeneration = generation.current;
    setState(current => ({ ...current, status: 'loading-more', failedToken: null }));
    try {
      const query = new URLSearchParams({ continuationToken: token });
      const page = await getPage(`${url}?${query}`, undefined, chronological);
      if (generation.current === currentGeneration)
        setState(current => ({ ...current, status: 'ready', items: [...current.items, ...page.items], token: page.continuationToken, failedToken: null, reason: null }));
    } catch (error) {
      if (generation.current === currentGeneration)
        setState(current => chronological && ['history-changed', 'history-invalid'].includes(error.message)
          ? { ...current, status: 'error', items: [], token: null, failedToken: null, reason: error.message }
          : { ...current, status: 'more-error', failedToken: token, reason: error.message });
    }
  }

  const visible = state.url === url ? state : { status: 'loading', items: [], token: null, failedToken: null, reason: null };
  return {
    ...visible,
    retry: () => setAttempt(value => value + 1),
    loadMore: () => loadMore(visible.failedToken ?? visible.token),
  };
}

async function getPage(url, signal, chronological = false) {
  const page = await getJson(url, signal, chronological);
  if (!Array.isArray(page.items) || (page.continuationToken != null && typeof page.continuationToken !== 'string') ||
      (chronological && page.items.some(item => typeof item.id !== 'string' || typeof item.operation !== 'string' ||
        !validAmount(item.amount) || !validAmount(item.cashAfter) || !/^\d{4}-\d{2}-\d{2}$/.test(item.effectiveOn) ||
        !dateLabel(item.effectiveOn) || !dateLabel(item.recordedAt) || typeof item.historical !== 'boolean')))
    throw new Error('Invalid list response');
  return page;
}

function money(value, currency) {
  if (!currency) return 'Currency not set';
  if (typeof value !== 'string' || !/^-?\d+\.\d{2}$/.test(value)) return 'Unavailable';
  const negative = value.startsWith('-');
  const [whole, fraction] = (negative ? value.slice(1) : value).split('.');
  const grouped = whole.replace(/\B(?=(\d{3})+(?!\d))/g, ',');
  return `${negative ? '−' : ''}${currency === 'USD' ? '$' : `${currency} `}${grouped}.${fraction}`;
}

function validAmount(value) {
  return typeof value === 'string' && /^-?\d+\.\d{2}$/.test(value);
}

function dateLabel(value) {
  if (!value) return null;
  const date = new Date(value.length === 10 ? `${value}T00:00:00Z` : value);
  return Number.isNaN(date.getTime()) ? null : new Intl.DateTimeFormat('en-US', {
    month: 'short', day: 'numeric', year: 'numeric', timeZone: 'UTC',
  }).format(date);
}

function label(value) {
  const labels = {
    inprogress: 'In progress', planned: 'Planned', completed: 'Completed', cancelled: 'Cancelled',
    unfunded: 'Unfunded', active: 'Active', closed: 'Closed',
    deposit: 'Cash deposit', withdrawal: 'Cash withdrawal', 'gig-payout': 'Gig payout',
    'gig-payout-reversal': 'Gig payout reversal', 'investment-funding': 'Investment funding',
    daily: 'Daily', monthly: 'Monthly', quarterly: 'Quarterly', annually: 'Annual', simple: 'Simple interest',
  };
  return labels[value] ?? value;
}

function PageStatus({ page, name, empty }) {
  if (page.status === 'loading') return <p className="story-muted">Loading {name}...</p>;
  if (page.status === 'error') return (
    <div role="alert"><p>Unable to load {name}.</p><button className="story-link" type="button" onClick={page.retry}>Try again</button></div>
  );
  if (!page.items.length && !page.token && page.status === 'ready') return <p className="story-muted">{empty}</p>;
  return null;
}

function MoreButton({ page, name }) {
  if (!page.token && page.status !== 'more-error') return null;
  return (
    <div className="story-more">
      {page.status === 'more-error' && <p role="alert">Unable to load more {name}.</p>}
      <button className="story-link" type="button" disabled={page.status === 'loading-more'} onClick={page.loadMore}>
        {page.status === 'loading-more' ? 'Loading...' : page.status === 'more-error' ? 'Retry' : `Load more ${name}`}
      </button>
    </div>
  );
}

function Investments({ balance, currency, detailed, profileId, revision, journey, core }) {
  const balanceId = balance.id;
  const page = usePage(`/api/balances/${encodeURIComponent(balanceId)}/investments`, revision);
  return (
    <section className="story-panel" aria-labelledby="investments-title">
      <div className="story-panel-top"><span className="story-icon" aria-hidden="true">🌿</span>
        <h2 id="investments-title">{detailed ? 'Your investments' : 'Growing savings'}</h2></div>
      <PageStatus page={page} name="investments" empty="No investments yet." />
      {page.items.length > 0 && <ul className="story-list">{page.items.map(investment => {
        const valuationDate = dateLabel(investment.valuationAsOf);
        const valuationAvailable = investment.valuationAvailable === true &&
          validAmount(investment.currentValue) && validAmount(investment.growth) && valuationDate;
        return <li key={investment.id}>
          <div className="story-row"><strong>{investment.kind === 'fixed-rate' ? 'Fixed-rate investment' : 'Market-linked investment'}</strong>
            <span className="story-badge">{label(investment.state)}</span></div>
          <p className="story-muted story-small">
            {investment.state === 'unfunded' ? 'Not funded' : `Original amount: ${money(investment.principal, currency)}`}
            {investment.fundedOn && ` · ${investment.origin === 'historical' ? 'Started' : 'Funded'} ${dateLabel(investment.fundedOn)}`}
          </p>
          {investment.journeyId && <p className="story-muted story-small">
            {`Part of a historical gig and investment journey${dateLabel(investment.recordedAt) ? ` recorded on ${dateLabel(investment.recordedAt)}` : ''}.`}
          </p>}
          {investment.state === 'active' && (valuationAvailable ? (
            <dl className="story-investment-values">
              <div><dt>Current value · {valuationDate}</dt><dd>{money(investment.currentValue, currency)}</dd></div>
              <div><dt>Growth since funding</dt><dd>{money(investment.growth, currency)}</dd></div>
            </dl>
          ) : (
            <div className="story-small">
              <p>Current value and growth unavailable.</p>
              {investment.valuationUnavailableReason && <p className="story-muted">{investment.valuationUnavailableReason}</p>}
              <button className="story-link" type="button" onClick={page.retry}>Retry valuation</button>
            </div>
          ))}
          {investment.state === 'closed' && investment.closingValue != null &&
            <p className="story-small">Closing value: {money(investment.closingValue, currency)}</p>}
          {detailed && investment.kind === 'fixed-rate' && investment.terms && (
            <p className="story-small">{investment.terms.annualRatePercent}% annual rate · {label(investment.terms.compounding)}</p>
          )}
          {investment.state === 'unfunded' && investment.kind === 'fixed-rate' && core.enabled &&
            <button className="story-link" type="button" disabled={core.blocked}
              onClick={() => core.startFunding(investment)}>Fund investment</button>}
          {investment.journeyId && journey.enabled && <button className="story-link" type="button" disabled={journey.blocked}
            onClick={() => journey.remove({ id: investment.journeyId, type: 'investment', resourceId: investment.id, amount: investment.principal, date: investment.fundedOn,
              rate: investment.terms?.annualRatePercent, compounding: investment.terms?.compounding })}>Remove historical journey</button>}
        </li>;
      })}</ul>}
      <MoreButton page={page} name="investments" />
      {core.enabled && <div className="story-panel-link"><button className="button" type="button" disabled={core.blocked}
        onClick={core.startInvestment}>Add investment</button></div>}
      {currency !== 'USD' ? <div className="notice story-panel-link" role="alert">
        Investments require a USD balance. {currency ? `This balance uses ${currency}.` : 'No balance currency is set.'}{' '}
        <a href={`/portal?view=profiles&edit=${encodeURIComponent(profileId)}`}>Edit profile currency</a>.
      </div> : journey.enabled ? <div className="story-panel-link"><button className="button" type="button" disabled={journey.blocked}
        onClick={journey.start}>Record a past journey</button></div>
        : balance.financialWritesEnabled && <p className="story-small story-muted">Recording a historical gig and investment journey is not available yet.</p>}
      {!detailed && <a className="story-link story-panel-link" href={`/portal?view=investments&id=${encodeURIComponent(profileId)}`}>Explore investments →</a>}
    </section>
  );
}

function Gigs({ balanceId, currency, revision, journey, core }) {
  const page = usePage(`/api/balances/${encodeURIComponent(balanceId)}/gigs`, revision);
  return (
    <section className="story-panel" aria-labelledby="gigs-title">
      <div className="story-panel-top"><span className="story-icon story-icon-sand" aria-hidden="true">✦</span><h2 id="gigs-title">Small jobs</h2></div>
      <PageStatus page={page} name="gigs" empty="No gigs yet." />
      {page.items.length > 0 && <ul className="story-list">{page.items.map(gig => (
        <li key={gig.id}>
          <div className="story-row"><strong>{gig.name}</strong><span className="story-badge story-badge-sand">{label(gig.state)}</span></div>
          <p className="story-muted story-small">Virtual payout: {money(gig.payout, currency)}{gig.startDate && ` · Started ${dateLabel(gig.startDate)}`}</p>
          {gig.description && <p className="story-small">{gig.description}</p>}
          {['planned', 'inprogress'].includes(gig.state) && core.enabled &&
            <button className="story-link" type="button" disabled={core.blocked}
              onClick={() => core.completeGig(gig)}>Complete gig</button>}
          {gig.journeyId && journey.enabled && <button className="story-link" type="button" disabled={journey.blocked}
            onClick={() => journey.remove({ id: gig.journeyId, type: 'gig', resourceId: gig.id, name: gig.name, amount: gig.payout, date: gig.completedOn })}>Remove historical journey</button>}
        </li>
      ))}</ul>}
      <MoreButton page={page} name="gigs" />
      {core.enabled && <div className="story-panel-link"><button className="button" type="button" disabled={core.blocked}
        onClick={core.startGig}>Add gig</button></div>}
    </section>
  );
}

function Ledger({ balanceId, currency, revision }) {
  const page = usePage(`/api/balances/${encodeURIComponent(balanceId)}/ledger`, revision, true);
  return (
    <section className="story-panel" aria-labelledby="ledger-title">
      <h2 id="ledger-title">Latest money moments</h2>
      {page.status === 'error' ? <div role="alert">
        <p>{page.reason === 'history-changed' ? 'Activity changed while loading. Reload from the beginning.' :
          page.reason === 'history-invalid' ? 'Chronological cash history cannot be reconstructed.' : 'Chronological activity is unavailable.'}</p>
        <button className="story-link" type="button" onClick={page.retry}>Reload activity</button>
      </div> : <PageStatus page={page} name="activity" empty="No activity yet." />}
      {page.items.length > 0 && <ul className="story-list">{page.items.map(entry => (
        <li className="story-row" key={entry.id}>
          <div><strong>{label(entry.operation)}</strong>
            <p className="story-muted story-small">{dateLabel(entry.effectiveOn)}
              {entry.historical && ` · Recorded ${dateLabel(entry.recordedAt)}`}</p>
            <p className="story-muted story-small">Cash immediately after this event: {money(entry.cashAfter, currency)}</p></div>
          <strong>{money(entry.amount, currency)}</strong>
        </li>
      ))}</ul>}
      <MoreButton page={page} name="activity" />
    </section>
  );
}

export default function ProfileStoryPage({ profileId, investmentsPage, session }) {
  const profile = useResource(profileId ? `/api/managed-profiles/${encodeURIComponent(profileId)}` : null);
  const balance = useResource(profile.status === 'ready' && !profile.data.deletionPending
    ? `/api/managed-profiles/${encodeURIComponent(profileId)}/balance` : null);
  const profileUrl = `/portal?view=profile&id=${encodeURIComponent(profileId ?? '')}`;
  const editUrl = `/portal?view=profiles&edit=${encodeURIComponent(profileId ?? '')}`;
  const currency = balance.data?.currency;
  const totalAvailable = balance.data?.investmentTotalAvailable === true && validAmount(balance.data.investmentTotal);
  const netWorthAvailable = balance.data?.netWorthAvailable === true && validAmount(balance.data.netWorth);
  const totalDate = dateLabel(balance.data?.valuationAsOf);
  const [revision, setRevision] = useState(0);

  return (
    <section className="portal wrap story-page">
      <a className="back-link" href={investmentsPage ? profileUrl : '/portal?view=profiles'}>
        ← {investmentsPage ? 'Back to profile' : 'Back to profiles'}
      </a>
      {!profileId || profile.status === 'missing' ? <p role="alert">This profile no longer exists or is unavailable.</p>
        : profile.status === 'error' ? <div role="alert"><p>Unable to load this profile.</p><button className="button button-outline" onClick={profile.retry}>Try again</button></div>
          : profile.status === 'loading' ? <p>Loading profile...</p> : (
            <>
              <div className="story-heading">
                <div><p className="story-eyebrow">{investmentsPage ? 'Plant a seed' : 'A little progress, every day'}</p>
                  <h1>{investmentsPage ? 'Growing savings' : `Growing with ${profile.data.displayName}`} <span aria-hidden="true">🌿</span></h1>
                  <p className="story-muted">{investmentsPage ? 'Explore what steady growth can look like.' : `A snapshot of ${profile.data.displayName}'s virtual money journey.`}</p>
                </div>
                {!investmentsPage && <a className="button button-outline" href={editUrl}>{profile.data.deletionPending ? 'Continue deletion' : 'Edit profile'}</a>}
              </div>
              {profile.data.deletionPending ? <p className="notice">Deletion is in progress. <a href={editUrl}>Continue deletion</a> to remove this profile and its records.</p>
                : balance.status === 'loading' ? <p>Loading balance...</p>
                  : balance.status !== 'ready' ? <div className="notice" role="alert"><p>Unable to load this profile's balance.</p><button className="story-link" onClick={balance.retry}>Try again</button></div>
                    : (
                      <>
                        <div className="story-hero">
                          <div className="story-row"><div>
                            <p className="story-eyebrow">{investmentsPage ? 'Investment total' : 'The big picture'}</p>
                            <p className="story-amount">{investmentsPage
                              ? (totalAvailable ? money(balance.data.investmentTotal, currency) : 'Unavailable')
                              : (netWorthAvailable ? money(balance.data.netWorth, currency) : 'Unavailable')}</p>
                            <p className="story-muted">{investmentsPage ? 'Total investment value' : 'Total net worth'}
                              {(investmentsPage ? totalAvailable : netWorthAvailable)
                                ? (totalDate ? ` · as of ${totalDate}` : '')
                                : ` · ${balance.data.valuationUnavailableReason ?? 'Total investment value is not available yet.'}`}</p>
                          </div><span className="story-sprout" aria-hidden="true">🌱</span></div>
                          {!investmentsPage && <div className="story-balance"><div><span>Ready to use</span>
                            <strong>{balance.data.currency ? `${money(balance.data.cash, currency)} cash` : 'Currency not set'}</strong></div>
                            <div><span>Growing</span><strong>{totalAvailable
                              ? `${money(balance.data.investmentTotal, currency)} invested`
                              : 'Total investment value unavailable'}</strong></div></div>}
                        </div>
                        <p className="story-footnote">These are virtual records, not real accounts or money. {!balance.data.financialWritesEnabled && 'Financial actions are not available yet.'}</p>
                        <HistoricalJourney key={balance.data.id} balance={balance.data} session={session} onChanged={async () => {
                          setRevision(value => value + 1);
                          await balance.refresh();
                        }}>
                          {journey => <CoreMoneyActions key={balance.data.id} balance={balance.data} session={session} onChanged={async () => {
                            setRevision(value => value + 1);
                            await balance.refresh();
                          }}>
                            {core => {
                              const coreControls = { ...core, blocked: core.blocked || journey.blocked };
                              const journeyControls = { ...journey, blocked: journey.blocked || core.blocked };
                              return <>
                                {!investmentsPage && core.enabled && <div className="actions story-cash-actions">
                                  <button className="button" type="button" disabled={coreControls.blocked}
                                    onClick={() => core.startCash('deposit')}>Add cash</button>
                                  <button className="button button-outline" type="button" disabled={coreControls.blocked}
                                    onClick={() => core.startCash('withdrawal')}>Withdraw cash</button>
                                </div>}
                                <div className={investmentsPage ? 'story-stack' : 'story-grid'}>
                                  <Investments balance={balance.data} currency={currency} detailed={investmentsPage} profileId={profileId} revision={revision} journey={journeyControls} core={coreControls} />
                                  {!investmentsPage && <Gigs balanceId={balance.data.id} currency={currency} revision={revision} journey={journeyControls} core={coreControls} />}
                                </div>
                                {!investmentsPage && <Ledger balanceId={balance.data.id} currency={currency} revision={revision} />}
                              </>;
                            }}
                          </CoreMoneyActions>}
                        </HistoricalJourney>
                        {investmentsPage && <p className="story-note"><strong>About transfers:</strong> Closing investments and market-linked funding and prices are not available yet.</p>}
                      </>
                    )}
            </>
          )}
    </section>
  );
}
