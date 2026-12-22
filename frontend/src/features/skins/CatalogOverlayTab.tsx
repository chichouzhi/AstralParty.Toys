import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { post, subscribeHostMessage } from '@/bridge/host';
import { useI18n } from '@/i18n/context';
import { SkinsFrameHead } from './skinsHelpers';

interface OverlayStatus {
  state: string;
  installed: boolean;
  reverted: boolean;
  needsReapply: boolean;
  redirectCount: number;
  catalog: string;
  catalogName: string;
  catalogSize: number;
  skinBundle: string;
  opCount: number;
  textureCount: number;
  assetCount: number;
  error?: string;
}

interface OverlaySkin {
  index: number;
  controller: string;
  skinId: number | null;
  card: string;
  profile: string;
  card2: string;
  rolePhoto: string;
  walk: string;
  missing: string[];
}

interface OverlayHero {
  heroId: number;
  skinCount: number;
  skins: OverlaySkin[];
}

interface OverlayCatalog {
  heroes: OverlayHero[];
  total: number;
  state: string;
}

interface OverlayTexturePlan {
  row: number;
  field: number;
  address: string;
  source: string;
}

interface OverlayAssetPlan {
  row: number;
  address: string;
  source: string;
}

interface OverlayIssue {
  row: number;
  code: string;
  message: string;
}

interface OverlayPlan {
  token: string;
  rows: unknown[];
  operations: unknown[];
  textures: OverlayTexturePlan[];
  assets: OverlayAssetPlan[];
  errors: OverlayIssue[];
  warnings: OverlayIssue[];
  summary: { rows: number; operations: number; textures: number; assets: number };
  state: string;
}

interface OverlayThumb {
  address: string;
  data: string;
  size: number[];
  error?: string;
}

interface OverlayRowState {
  id: number;
  heroId: number;
  target: number;
  source: number;
  textures: number[];
  walk: boolean;
}

const TEXTURE_FIELDS = [7, 14, 17, 23] as const;
const THUMB_FIELDS = new Set([7, 14]);
const FIELD_LABELS: Record<number, string> = {
  7: 'catalogOverlay.field.card',
  14: 'catalogOverlay.field.profile',
  17: 'catalogOverlay.field.card2',
  23: 'catalogOverlay.field.rolephoto',
};

let rowSequence = 0;

function toPlanRow(row: OverlayRowState) {
  return {
    heroId: row.heroId,
    target: row.target,
    source: row.source,
    textures: [...row.textures].sort((left, right) => left - right),
    walk: row.walk,
  };
}

export function CatalogOverlayTab({ onManageGames }: { onManageGames: () => void }) {
  const { t } = useI18n();
  const [status, setStatus] = useState<OverlayStatus | null>(null);
  const [catalog, setCatalog] = useState<OverlayCatalog | null>(null);
  const [rows, setRows] = useState<OverlayRowState[]>([]);
  const [plan, setPlan] = useState<OverlayPlan | null>(null);
  const [thumbs, setThumbs] = useState<Record<string, OverlayThumb>>({});
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const [busy, setBusy] = useState(false);
  const [showAllHeroes, setShowAllHeroes] = useState(false);
  const [catalogError, setCatalogError] = useState('');

  const requestIdRef = useRef(0);
  const planRequestRef = useRef('');
  const planTimerRef = useRef<number | undefined>(undefined);
  const thumbsRef = useRef<Record<string, OverlayThumb>>({});
  const rowsRef = useRef<OverlayRowState[]>([]);

  const nextRequestId = useCallback(() => {
    requestIdRef.current += 1;
    return String(requestIdRef.current);
  }, []);

  const requestThumbs = useCallback((nextPlan: OverlayPlan) => {
    const wanted: string[] = [];
    for (const texture of nextPlan.textures) {
      if (!THUMB_FIELDS.has(texture.field)) continue;
      for (const address of [texture.address, texture.source]) {
        if (address && !thumbsRef.current[address] && !wanted.includes(address)) wanted.push(address);
      }
    }
    for (let index = 0; index < wanted.length; index += 16) {
      post({ type: 'catalogOverlayThumbs', addresses: wanted.slice(index, index + 16) });
    }
  }, []);

  useEffect(() => {
    post({ type: 'catalogOverlayStatus' });
    post({ type: 'catalogOverlayCatalog' });
  }, []);

  useEffect(() => {
    thumbsRef.current = thumbs;
  }, [thumbs]);

  useEffect(() => {
    rowsRef.current = rows;
  }, [rows]);

  useEffect(() => {
    const unsubscribe = subscribeHostMessage((message) => {
      if (message.type === 'catalogOverlayStatus') {
        setStatus(message.payload as unknown as OverlayStatus);
      } else if (message.type === 'catalogOverlayCatalog') {
        setCatalog(message.payload as unknown as OverlayCatalog);
        setCatalogError('');
      } else if (message.type === 'catalogOverlayPlan') {
        if (message.requestId && message.requestId !== planRequestRef.current) return;
        const next = message.payload as unknown as OverlayPlan;
        setPlan(next);
        requestThumbs(next);
      } else if (message.type === 'catalogOverlayThumbs') {
        const payload = message.payload as unknown as { items?: OverlayThumb[] };
        setThumbs((previous) => {
          const next = { ...previous };
          for (const item of payload.items ?? []) next[item.address] = item;
          return next;
        });
      } else if (message.type === 'catalogOverlayApplied') {
        const payload = message.payload as unknown as { redirects?: number };
        setBusy(false);
        setError('');
        setNotice(t('catalogOverlay.installedToast', { count: payload.redirects ?? 0 }));
        setPlan(null);
        planRequestRef.current = '';
      } else if (message.type === 'catalogOverlayRepaired') {
        const payload = message.payload as unknown as { repaired?: boolean; reason?: string };
        setBusy(false);
        setError('');
        setNotice(payload.repaired ? t('catalogOverlay.repaired') : payload.reason || t('catalogOverlay.noRepair'));
      } else if (message.type === 'catalogOverlayReverted') {
        setBusy(false);
        setError('');
        setNotice(t('catalogOverlay.revertedNotice'));
      } else if (message.type === 'catalogOverlayError') {
        setBusy(false);
        setError(message.message);
      }
    });
    return unsubscribe;
  }, [requestThumbs, t]);

  const schedulePlan = useCallback(
    (nextRows: OverlayRowState[]) => {
      window.clearTimeout(planTimerRef.current);
      // 行已经变了：旧计划立即作废，防抖和后端计算期间不拿旧计划渲染/解锁安装。
      planRequestRef.current = '';
      setPlan(null);
      if (nextRows.length === 0) return;
      planTimerRef.current = window.setTimeout(() => {
        const id = nextRequestId();
        planRequestRef.current = id;
        post({ type: 'catalogOverlayPlan', requestId: id, rows: nextRows.map(toPlanRow) });
      }, 300);
    },
    [nextRequestId],
  );

  const updateRows = useCallback(
    (next: OverlayRowState[]) => {
      setRows(next);
      rowsRef.current = next;
      schedulePlan(next);
    },
    [schedulePlan],
  );

  useEffect(
    () => () => {
      window.clearTimeout(planTimerRef.current);
    },
    [],
  );

  const heroesForSelect = catalog?.heroes ?? [];
  const heroesForAdding = useMemo(() => {
    const heroes = catalog?.heroes ?? [];
    return showAllHeroes ? heroes : heroes.filter((hero) => hero.skinCount >= 2);
  }, [catalog, showAllHeroes]);

  const addRow = () => {
    const available = heroesForAdding.length > 0 ? heroesForAdding : catalog?.heroes ?? [];
    if (available.length === 0) return;
    const used = new Set(rowsRef.current.map((row) => row.heroId));
    const hero = available.find((item) => !used.has(item.heroId)) ?? available[0];
    if (!hero) return;
    const next: OverlayRowState[] = [
      ...rowsRef.current,
      {
        id: (rowSequence += 1),
        heroId: hero.heroId,
        target: 0,
        source: hero.skinCount > 1 ? 1 : 0,
        textures: [...TEXTURE_FIELDS],
        walk: true,
      },
    ];
    updateRows(next);
  };

  const removeRow = (id: number) => {
    updateRows(rowsRef.current.filter((row) => row.id !== id));
  };

  const changeHero = (id: number, heroId: number) => {
    const hero = catalog?.heroes.find((item) => item.heroId === heroId);
    updateRows(
      rowsRef.current.map((row) =>
        row.id === id
          ? {
              ...row,
              heroId,
              target: 0,
              source: hero && hero.skinCount > 1 ? 1 : 0,
              textures: [...TEXTURE_FIELDS],
              walk: true,
            }
          : row,
      ),
    );
  };

  const changeTarget = (id: number, target: number) => {
    updateRows(
      rowsRef.current.map((row) =>
        row.id === id
          ? {
              ...row,
              target,
              textures: target === 0 ? [...TEXTURE_FIELDS] : [],
              walk: target === 0,
            }
          : row,
      ),
    );
  };

  const changeSource = (id: number, source: number) => {
    updateRows(rowsRef.current.map((row) => (row.id === id ? { ...row, source } : row)));
  };

  const toggleTexture = (id: number, field: number, checked: boolean) => {
    updateRows(
      rowsRef.current.map((row) => {
        if (row.id !== id) return row;
        const textures = checked
          ? [...new Set([...row.textures, field])].sort((left, right) => left - right)
          : row.textures.filter((item) => item !== field);
        return { ...row, textures };
      }),
    );
  };

  const toggleWalk = (id: number, checked: boolean) => {
    updateRows(rowsRef.current.map((row) => (row.id === id ? { ...row, walk: checked } : row)));
  };

  const blocker = useMemo(() => {
    if (!status) return t('catalogOverlay.state.loading');
    if (status.state === 'installed') return t('catalogOverlay.blocker.installed');
    if (status.state === 'needs_reapply') return t('catalogOverlay.blocker.needsReapply');
    if (rows.length === 0) return t('catalogOverlay.blocker.noRows');
    if (!plan) return t('catalogOverlay.blocker.planning');
    if (plan.errors.length > 0) return t('catalogOverlay.blocker.errors');
    if (!plan.token) return t('catalogOverlay.blocker.planning');
    return '';
  }, [plan, rows.length, status, t]);

  const install = () => {
    if (busy || blocker || !plan) return;
    if (!window.confirm(t('catalogOverlay.installConfirm'))) return;
    setBusy(true);
    setError('');
    setNotice('');
    const id = nextRequestId();
    post({ type: 'catalogOverlayApply', requestId: id, token: plan.token, rows: rows.map(toPlanRow) });
  };

  const repair = () => {
    if (busy) return;
    setBusy(true);
    setError('');
    setNotice('');
    post({ type: 'catalogOverlayRepair', requestId: nextRequestId() });
  };

  const revert = () => {
    if (busy) return;
    const hotUpdated = status?.state === 'needs_reapply';
    if (!window.confirm(t(hotUpdated ? 'catalogOverlay.confirmRevertHotUpdated' : 'catalogOverlay.confirmRevert'))) return;
    setBusy(true);
    setError('');
    setNotice('');
    post({ type: 'catalogOverlayRevert', requestId: nextRequestId(), acceptCurrent: hotUpdated });
  };

  const stateText = !status
    ? t('catalogOverlay.state.loading')
    : status.error
      ? status.error
      : status.state === 'installed'
        ? t('catalogOverlay.state.installed', { count: status.redirectCount })
        : status.state === 'reverted'
          ? t('catalogOverlay.state.reverted')
          : status.state === 'needs_reapply'
            ? t('catalogOverlay.state.needsReapply')
            : t('catalogOverlay.state.notInstalled');

  return (
    <>
      <SkinsFrameHead onManageGames={onManageGames} />

      <div className="v2-card" style={{ padding: '16px 18px', display: 'grid', gap: 10 }}>
        <div style={{ display: 'flex', justifyContent: 'space-between', gap: 12, flexWrap: 'wrap', alignItems: 'flex-start' }}>
          <div style={{ minWidth: 260 }}>
            <b>{t('catalogOverlay.title')}</b>
            <p className="v2-muted" style={{ margin: '4px 0 0', lineHeight: 1.55 }}>
              {t('catalogOverlay.subtitle')}
            </p>
          </div>
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
            <button type="button" className="v2-btn ghost" onClick={() => post({ type: 'catalogOverlayStatus' })}>
              {t('catalogOverlay.refresh')}
            </button>
            <button
              type="button"
              className="v2-btn primary"
              onClick={repair}
              disabled={busy || !status || status.state !== 'needs_reapply'}
            >
              {t('catalogOverlay.repair')}
            </button>
            <button
              type="button"
              className="v2-btn ghost"
              onClick={revert}
              disabled={busy || !status || status.state === 'not_installed'}
            >
              {t('catalogOverlay.revert')}
            </button>
          </div>
        </div>
        <div className="v2-muted" style={{ fontSize: 13 }}>{stateText}</div>
        {error ? (
          <div className="v2-muted" style={{ fontSize: 13, color: 'var(--v2-danger)' }}>{error}</div>
        ) : null}
        {notice ? (
          <div className="v2-muted" style={{ fontSize: 13, color: 'var(--v2-good, #7bd88f)' }}>{notice}</div>
        ) : null}
        {catalogError ? (
          <div className="v2-muted" style={{ fontSize: 13, color: 'var(--v2-danger)' }}>{catalogError}</div>
        ) : null}
      </div>

      {rows.map((row, index) => {
        const hero = heroesForSelect.find((item) => item.heroId === row.heroId);
        const skins = hero?.skins ?? [];
        // 与后端一致：跳过「来源=基础皮肤」的行不占用该角色的固定地址，由第一条来源不是基础皮肤的行占用。
        const firstForHero = rows.findIndex((item) => item.heroId === row.heroId && item.source !== 0) === index;
        const extrasDisabled = row.source === 0 || !firstForHero;
        const note =
          row.source === 0
            ? t('catalogOverlay.note.sourceBase')
            : !firstForHero
              ? t('catalogOverlay.note.claimed')
              : row.target !== 0
                ? t('catalogOverlay.note.targetNotBase')
                : '';
        const planThumbs = (plan?.textures ?? []).filter(
          (item) => item.row === index && THUMB_FIELDS.has(item.field),
        );
        const issues = [
          ...(plan?.errors ?? []).filter((item) => item.row === index).map((item) => ({ ...item, error: true })),
          ...(plan?.warnings ?? []).filter((item) => item.row === index).map((item) => ({ ...item, error: false })),
        ];
        return (
          <div key={row.id} className="v2-card" style={{ padding: '14px 16px', display: 'grid', gap: 10, marginTop: 10 }}>
            <div style={{ display: 'flex', gap: 12, flexWrap: 'wrap', alignItems: 'center' }}>
              <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, fontSize: 13 }}>
                {t('catalogOverlay.hero')}
                <select
                  className="v2-select"
                  aria-label={t('catalogOverlay.hero')}
                  value={row.heroId}
                  onChange={(event) => changeHero(row.id, Number(event.target.value))}
                >
                  {heroesForSelect.map((item) => (
                    <option key={item.heroId} value={item.heroId}>
                      {t('catalogOverlay.heroOption', { hero: item.heroId, count: item.skinCount })}
                    </option>
                  ))}
                </select>
              </label>
              <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, fontSize: 13 }}>
                {t('catalogOverlay.target')}
                <select
                  className="v2-select"
                  aria-label={t('catalogOverlay.target')}
                  value={row.target}
                  onChange={(event) => changeTarget(row.id, Number(event.target.value))}
                >
                  {skins.map((skin) => (
                    <option key={skin.index} value={skin.index}>
                      {t('catalogOverlay.skinOption', { index: skin.index, controller: skin.controller || `#${skin.index}` })}
                    </option>
                  ))}
                </select>
              </label>
              <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, fontSize: 13 }}>
                {t('catalogOverlay.source')}
                <select
                  className="v2-select"
                  aria-label={t('catalogOverlay.source')}
                  value={row.source}
                  onChange={(event) => changeSource(row.id, Number(event.target.value))}
                >
                  {skins.map((skin) => (
                    <option key={skin.index} value={skin.index}>
                      {t('catalogOverlay.skinOption', { index: skin.index, controller: skin.controller || `#${skin.index}` })}
                    </option>
                  ))}
                </select>
              </label>
              <button
                type="button"
                className="v2-btn ghost"
                style={{ marginLeft: 'auto' }}
                onClick={() => removeRow(row.id)}
                title={t('catalogOverlay.remove')}
              >
                ✕
              </button>
            </div>

            <div style={{ display: 'flex', gap: 14, flexWrap: 'wrap', alignItems: 'center', fontSize: 13 }}>
              {TEXTURE_FIELDS.map((field) => (
                <label key={field} style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
                  <input
                    type="checkbox"
                    checked={row.textures.includes(field)}
                    disabled={extrasDisabled}
                    onChange={(event) => toggleTexture(row.id, field, event.target.checked)}
                  />
                  {t(FIELD_LABELS[field] ?? `#${field}`)}
                </label>
              ))}
              <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
                <input
                  type="checkbox"
                  checked={row.walk}
                  disabled={extrasDisabled}
                  onChange={(event) => toggleWalk(row.id, event.target.checked)}
                />
                {t('catalogOverlay.field.walk')}
              </label>
              {note ? <span className="v2-muted" style={{ fontSize: 12 }}>{note}</span> : null}
            </div>

            {planThumbs.map((texture) => {
              const before = thumbs[texture.address];
              const after = thumbs[texture.source];
              const sizeOf = (item?: OverlayThumb) =>
                item && item.size && item.size.length === 2 && (item.size[0] ?? 0) > 0
                  ? `${item.size[0] ?? 0}×${item.size[1] ?? 0}`
                  : '?';
              return (
                <div
                  key={`${texture.field}-${texture.address}`}
                  style={{ display: 'flex', alignItems: 'center', gap: 10, flexWrap: 'wrap' }}
                >
                  <span className="v2-muted" style={{ width: 64, fontSize: 12 }}>
                    {t(FIELD_LABELS[texture.field] ?? `#${texture.field}`)}
                  </span>
                  <Thumb item={before} />
                  <span className="v2-muted">→</span>
                  <Thumb item={after} />
                  <small className="v2-muted">{sizeOf(before)} → {sizeOf(after)}</small>
                </div>
              );
            })}

            {issues.map((issue, issueIndex) => (
              <div
                key={`${issue.code}-${issueIndex}`}
                style={{
                  fontSize: 12,
                  color: issue.error ? 'var(--v2-danger)' : 'var(--v2-warn, #e0b341)',
                  lineHeight: 1.5,
                }}
              >
                {issue.message}
              </div>
            ))}
          </div>
        );
      })}

      <div className="v2-card" style={{ padding: '14px 16px', marginTop: 10, display: 'grid', gap: 10 }}>
        <div style={{ display: 'flex', gap: 14, flexWrap: 'wrap', alignItems: 'center' }}>
          <button
            type="button"
            className="v2-btn ghost"
            onClick={addRow}
            disabled={!catalog || catalog.heroes.length === 0 || rows.length >= 32}
          >
            {t('catalogOverlay.addRow')}
          </button>
          <label style={{ display: 'inline-flex', alignItems: 'center', gap: 6, fontSize: 13, cursor: 'pointer' }}>
            <input
              type="checkbox"
              checked={showAllHeroes}
              onChange={(event) => setShowAllHeroes(event.target.checked)}
            />
            {t('catalogOverlay.allHeroes')}
          </label>
          {plan ? (
            <span className="v2-muted" style={{ fontSize: 12 }}>
              {t('catalogOverlay.summary', {
                rows: plan.summary.rows,
                operations: plan.summary.operations,
                textures: plan.summary.textures,
                assets: plan.summary.assets,
              })}
            </span>
          ) : null}
        </div>
        <div style={{ display: 'flex', gap: 12, alignItems: 'center', flexWrap: 'wrap' }}>
          <button type="button" className="v2-btn primary" onClick={install} disabled={busy || !!blocker}>
            {t('catalogOverlay.install')}
          </button>
          {blocker ? <span className="v2-muted" style={{ fontSize: 12 }}>{blocker}</span> : null}
        </div>
      </div>
    </>
  );
}

function Thumb({ item }: { item?: OverlayThumb }) {
  const { t } = useI18n();
  if (item?.data) {
    return (
      <img
        src={`data:image/png;base64,${item.data}`}
        alt=""
        style={{
          width: 76,
          height: 76,
          objectFit: 'contain',
          borderRadius: 8,
          border: '1px solid var(--v2-border, rgba(127,127,127,0.35))',
          background: 'var(--v2-bg-soft, rgba(127,127,127,0.08))',
        }}
      />
    );
  }
  return (
    <span
      className="v2-muted"
      style={{
        width: 76,
        height: 76,
        display: 'inline-flex',
        alignItems: 'center',
        justifyContent: 'center',
        textAlign: 'center',
        fontSize: 10,
        borderRadius: 8,
        border: '1px solid var(--v2-border, rgba(127,127,127,0.35))',
      }}
    >
      {item?.error ? t('catalogOverlay.previewUnavailable') : t('catalogOverlay.previewLoading')}
    </span>
  );
}
