import { act, fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { App } from '@/App';
import { dispatchHostMessage } from '@/bridge/host';
import { useSkinsStore } from '@/features/skins/skinsStore';
import { useAppStore } from '@/stores/appStore';
import { useWebViewTestHarness } from './testHostHarness';

const STATUS = {
  state: 'not_installed',
  installed: false,
  reverted: false,
  needsReapply: false,
  redirectCount: 0,
  catalog: 'c:/game/catalog_3.3.0.json',
  catalogName: 'catalog_3.3.0.json',
  catalogSize: 100,
  skinBundle: '',
  opCount: 0,
  textureCount: 0,
  assetCount: 0,
};

const CATALOG = {
  state: 'not_installed',
  total: 1,
  heroes: [
    {
      heroId: 101,
      skinCount: 2,
      skins: [
        {
          index: 0, controller: 'Hero101', skinId: 100101001,
          card: 'UT_Hero_Card_101', profile: 'UT_Hero_ProfilePhoto_101',
          card2: 'UT_Hero_Card2_101', rolePhoto: 'UT_Hero_RolePhoto_101',
          walk: 'Hero101_Walk_PC', missing: [],
        },
        {
          index: 1, controller: 'Hero101_01', skinId: 100101003,
          card: 'UT_Hero_Card_101_01', profile: 'UT_Hero_ProfilePhoto_101_01',
          card2: 'UT_Hero_Card2_101_01', rolePhoto: 'UT_Hero_RolePhoto_101_01',
          walk: 'Hero101_01_Walk_PC', missing: [],
        },
      ],
    },
  ],
};

function openOverlay(postedMessages: unknown[]) {
  useAppStore.setState({ currentPage: 'skins' });
  render(<App />);
  act(() => {
    useSkinsStore.setState({ tab: 'catalogOverlay' });
  });
  return postedMessages;
}

describe('CatalogOverlayTab', () => {
  const posted = useWebViewTestHarness();

  it('adds a row, requests a plan, renders thumbnails and enables install', async () => {
    openOverlay(posted);
    expect(posted.some((message) => (message as { type: string }).type === 'catalogOverlayStatus')).toBe(true);
    expect(posted.some((message) => (message as { type: string }).type === 'catalogOverlayCatalog')).toBe(true);

    act(() => {
      dispatchHostMessage({ type: 'catalogOverlayStatus', payload: STATUS });
      dispatchHostMessage({ type: 'catalogOverlayCatalog', payload: CATALOG });
    });
    fireEvent.click(screen.getByText('+ 添加一行'));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 350));
    });

    const planMessage = posted.filter((message) => (message as { type: string }).type === 'catalogOverlayPlan').pop() as
      | { requestId?: string; rows: unknown[] }
      | undefined;
    expect(planMessage).toBeTruthy();
    expect(planMessage!.rows[0]).toMatchObject({
      heroId: 101, target: 0, source: 1, textures: [7, 14, 17, 23], walk: true,
    });

    act(() => {
      dispatchHostMessage({
        type: 'catalogOverlayPlan',
        requestId: planMessage!.requestId,
        payload: {
          token: 'token-1',
          rows: [],
          operations: [{}],
          textures: [{ row: 0, field: 7, address: 'UT_Hero_Card_101', source: 'UT_Hero_Card_101_01' }],
          assets: [],
          errors: [],
          warnings: [],
          summary: { rows: 1, operations: 1, textures: 1, assets: 0 },
          state: 'not_installed',
        },
      });
    });
    const thumbsMessage = posted.filter((message) => (message as { type: string }).type === 'catalogOverlayThumbs').pop() as
      | { addresses: string[] }
      | undefined;
    expect(thumbsMessage?.addresses).toEqual(['UT_Hero_Card_101', 'UT_Hero_Card_101_01']);

    act(() => {
      dispatchHostMessage({
        type: 'catalogOverlayThumbs',
        payload: {
          items: [
            { address: 'UT_Hero_Card_101', data: 'AAAA', size: [100, 200] },
            { address: 'UT_Hero_Card_101_01', data: 'BBBB', size: [100, 200] },
          ],
        },
      });
    });
    expect(screen.getByText('100×200 → 100×200')).toBeInTheDocument();
    expect(screen.getByText(/共 1 行/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '安装这批覆盖' })).not.toBeDisabled();
  });

  it('blocks install when installed and unchecks extras for non-base targets', async () => {
    openOverlay(posted);
    act(() => {
      dispatchHostMessage({
        type: 'catalogOverlayStatus',
        payload: { ...STATUS, state: 'installed', installed: true, redirectCount: 3 },
      });
      dispatchHostMessage({ type: 'catalogOverlayCatalog', payload: CATALOG });
    });
    fireEvent.click(screen.getByText('+ 添加一行'));
    expect(screen.getByText('已安装：先「还原」再换方案')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '安装这批覆盖' })).toBeDisabled();

    const targetSelect = screen.getByRole('combobox', { name: '把' });
    fireEvent.change(targetSelect, { target: { value: '1' } });
    expect(screen.getByText(/目标不是基础皮肤/)).toBeInTheDocument();
    const checkboxes = screen.getAllByRole('checkbox') as HTMLInputElement[];
    const walkBox = checkboxes[checkboxes.length - 1]!;
    expect(walkBox.checked).toBe(false);
  });

  it('confirms and sends acceptCurrent when reverting a hot-updated catalog', () => {
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(true);
    try {
      openOverlay(posted);
      act(() => {
        dispatchHostMessage({
          type: 'catalogOverlayStatus',
          payload: { ...STATUS, state: 'needs_reapply', needsReapply: true },
        });
        dispatchHostMessage({ type: 'catalogOverlayCatalog', payload: CATALOG });
      });
      fireEvent.click(screen.getByRole('button', { name: '还原' }));
      expect(confirmSpy).toHaveBeenCalledWith(expect.stringContaining('热更'));
      const revertMessage = posted
        .filter((message) => (message as { type: string }).type === 'catalogOverlayRevert')
        .pop() as { acceptCurrent?: boolean } | undefined;
      expect(revertMessage?.acceptCurrent).toBe(true);
    } finally {
      confirmSpy.mockRestore();
    }
  });
});
