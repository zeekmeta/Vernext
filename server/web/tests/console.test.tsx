import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { afterEach, beforeEach, expect, onTestFinished, test, vi } from 'vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryRouter, RouterProvider } from 'react-router-dom';
import { App } from '../src/App';
import { ThemeProvider } from '../src/theme';
import { ReleasePage } from '../src/pages/ReleasePage';
import { AppsPage } from '../src/pages/AppsPage';
import { AppWorkspacePage } from '../src/pages/AppWorkspacePage';
import type { AppView, ReleaseView } from '../src/api';
import type { components } from '../src/generated/api';

// 使用真实页面、路由与 Query 缓存，只在 HTTP 边界替换隔离服务。
const transport = vi.hoisted(() => {
  const fetch = vi.fn();
  const NativeRequest = globalThis.Request;
  vi.stubGlobal('Request', class extends NativeRequest {
    constructor(input: RequestInfo | URL, init?: RequestInit) {
      super(typeof input === 'string' ? new URL(input, 'http://localhost/') : input, init);
    }
  });
  vi.stubGlobal('fetch', fetch);
  return fetch;
});

let release: ReleaseView;
let summaries: components['schemas']['ReleaseSummaryView'][];
let authenticated: boolean;
let sessionFailure: boolean;
let writes: { method: string; path: string; body: Record<string, unknown> }[];
let delayedSave: ((response: Response) => void) | undefined;
let delaySave: boolean;
let loseForceResponse: boolean;
let failImpact: boolean;
let query: QueryClient;
let router: ReturnType<typeof createMemoryRouter>;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
let app: AppView;
const channels = (...names: string[]) => names.map(name => ({ name, targets: [] }));
const publication = { channel: 'stable', active: true, isForced: false, publishedAt: '2026-11-17T00:00:00Z' };
const summary = ({ id, version, notes, rids, revision, sealed, createdAt, publications }: ReleaseView) =>
  ({ id, version, notesPreview: notes, rids, revision, sealed, createdAt, publications });
const reads = (path: string) => transport.mock.calls.filter(([request]) => request.method === 'GET')
  .map(([request]) => new URL(request.url)).filter(url => url.pathname === path);

// 先让隔离服务生成响应，再暂缓交付，模拟写入前的快照晚于后续请求返回。
function delayNextResponse(method: string, path: string) {
  const respond = transport.getMockImplementation()!;
  let resume!: () => void;
  const gate = new Promise<void>(resolve => { resume = resolve; });
  let intercepted = false;
  transport.mockImplementation(async (request: Request) => {
    if (intercepted || request.method !== method || new URL(request.url).pathname !== path) return respond(request);
    intercepted = true;
    const response = await respond(request);
    await gate;
    return response;
  });
  onTestFinished(() => resume());
  return resume;
}

// 保留可进入详情的草稿在末尾，前面的记录只提供列表所需的字段。
function prepareHistory(count: number) {
  const draft = summary(release);
  summaries = Array.from({ length: count - 1 }, (_, index) => ({
    ...draft, id: `history-${index}`, version: `3.0.${count - index}`, notesPreview: `版本摘要 ${index}…`,
  }));
  summaries.push(draft);
  app = { ...app, releaseCount: count };
}

beforeEach(() => {
  release = { id: 'release', version: '2.0.0', notes: '原说明', revision: 1, sealed: false,
    rids: ['win-x64'], artifacts: [{ id: 'archive', rid: 'win-x64', fileName: 'app.zip', format: 'zip', size: 10, sha256: 'a'.repeat(64) }],
    publications: [], createdAt: '2026-11-11T00:00:00Z' };
  app = { appId: 'demo', name: '示例应用', publicKeyPem: '', channels: channels('stable'), releaseCount: 1, concurrencyStamp: 'base-stamp' };
  prepareHistory(1);
  authenticated = true; sessionFailure = false; writes = []; delaySave = false; delayedSave = undefined;
  loseForceResponse = false; failImpact = false;
  vi.stubGlobal('matchMedia', () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
  vi.spyOn(window, 'confirm').mockReturnValue(false);
  let createdApp: AppView | undefined;
  transport.mockClear();
  transport.mockImplementation(async (request: Request) => {
    const url = new URL(request.url);
    const path = url.pathname;
    if (path === '/api/session') {
      if (sessionFailure) throw new Error('临时网络错误');
      return json({ initialized: true, authenticated, username: authenticated ? 'admin' : null, csrfToken: 'test-csrf' });
    }
    if (request.method !== 'GET') {
      const text = await request.text();
      const body = text ? JSON.parse(text) : {};
      writes.push({ method: request.method, path, body });
      if (path === '/api/login') { authenticated = true; return new Response(null, { status: 204 }); }
      if (path === '/api/logout') { authenticated = false; return new Response(null, { status: 204 }); }
      if (path === '/api/apps' && request.method === 'POST') {
        createdApp = { ...app, appId: body.appId, name: body.name, channels: channels(...body.channels), releaseCount: 0 };
        return json(createdApp);
      }
      if (path === '/api/apps/demo' && request.method === 'PATCH') {
        if (body.concurrencyStamp !== app.concurrencyStamp) return json({ code: 'app_changed', detail: '设置冲突' }, 409);
        app = { ...app, name: String(body.name).trim(), channels: channels(...body.channels), concurrencyStamp: 'saved-stamp' };
        return json(app);
      }
      if (path === '/api/apps/demo/releases' && request.method === 'POST') {
        release = { ...release, ...body, id: 'created', version: body.version.trim(), artifacts: [] };
        summaries.unshift(summary(release));
        app = { ...app, releaseCount: summaries.length };
        return json(release);
      }
      if (delaySave && request.method === 'PATCH') return new Promise<Response>(resolve => { delayedSave = resolve; });
      const revision = request.method === 'DELETE' ? Number(url.searchParams.get('revision')) : body.revision;
      if (revision !== release.revision) return json({ code: 'draft_changed', detail: '草稿冲突' }, 409);
      if (path === `/api/apps/demo/releases/${release.id}` && request.method === 'DELETE') {
        summaries = summaries.filter(item => item.id !== release.id);
        app = { ...app, releaseCount: summaries.length };
        return new Response(null, { status: 204 });
      }
      if (request.method === 'PATCH') {
        release = { ...release, ...body, version: String(body.version).trim(), revision: release.revision + 1 };
        summaries = summaries.map(item => item.id === release.id ? summary(release) : item);
      }
      if (path.endsWith('/publications/stable/forced')) {
        release = { ...release, revision: release.revision + 1,
          publications: [{ channel: 'stable', active: true, isForced: body.isForced === true, publishedAt: '2026-11-17T00:00:00Z' }] };
        if (loseForceResponse) throw new Error('提交后响应丢失');
      }
      if (path.endsWith('/publications/stable') && request.method === 'DELETE') {
        release = { ...release, revision: release.revision + 1, publications: [{ ...publication, active: false }] };
      }
      return json(release);
    }
    if (path.endsWith('/releases/release')) return json(release);
    if (path.endsWith('/publication-impact')) {
      if (failImpact) throw new Error('影响预览不可用');
      return json([{ channel: 'stable', rid: 'win-x64', currentMinimumVersion: '1.5.0', optionalMinimumVersion: '1.5.0', forcedMinimumVersion: '2.0.0' }]);
    }
    if (path.endsWith('/releases')) {
      const offset = Number(url.searchParams.get('offset'));
      const limit = Number(url.searchParams.get('limit'));
      const history = path === '/api/apps/demo/releases' ? summaries : [];
      const items = history.slice(offset, offset + limit);
      return json({ items, totalCount: history.length, offset, limit, hasMore: offset + items.length < history.length });
    }
    const apps = createdApp ? [app, createdApp] : [app];
    if (path === '/api/app-options') return json(apps.map(({ appId, name }) => ({ appId, name })));
    if (path === '/api/apps') return json(apps);
    const current = apps.find(item => path === '/api/apps/' + item.appId);
    if (current) return json(current);
    if (path === '/api/apps/demo/integration') return json({
      appId: app.appId, publicKeyPem: app.publicKeyPem, serviceAddress: 'https://updates.example/', channels: app.channels.map(channel => channel.name),
    });
    if (path === '/api/apps/demo/tokens') return json([]);
    throw new Error('Unexpected HTTP request: ' + request.method + ' ' + path);
  });
});

afterEach(() => { cleanup(); query?.clear(); router?.dispose(); vi.restoreAllMocks(); });

async function open(page: 'release' | 'workspace' = 'release', search = '') {
  query = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity }, mutations: { retry: false } } });
  router = createMemoryRouter([{ element: <App />, children: [
    { path: '/apps', element: <AppsPage /> },
    { path: '/apps/:appId', element: <AppWorkspacePage /> },
    { path: '/apps/:appId/releases/:releaseId', element: <ReleasePage /> },
  ] }], { initialEntries: ['/apps', (page === 'release' ? '/apps/demo/releases/release' : '/apps/demo') + search] });
  render(<QueryClientProvider client={query}><ThemeProvider><RouterProvider router={router} /></ThemeProvider></QueryClientProvider>);
  if (page === 'release') await waitFor(() => expect((screen.getByRole('textbox', { name: '版本号' }) as HTMLInputElement).value).toBe('2.0.0'));
  else await screen.findByRole('tab', { name: '设置' });
}

async function refresh(key: string) {
  await act(async () => { await query.invalidateQueries({ queryKey: [key] }); });
}

async function createDraft() {
  fireEvent.click(screen.getByRole('button', { name: '新建版本' }));
  const dialog = await screen.findByRole('dialog');
  fireEvent.change(within(dialog).getByRole('textbox', { name: '版本号' }), { target: { value: ' 3.0.0 ' } });
  fireEvent.click(within(dialog).getByRole('button', { name: '创建草稿' }));
  await screen.findByRole('button', { name: '删除草稿' });
  await screen.findByDisplayValue('3.0.0');
}

async function deleteDraft() {
  fireEvent.click(await screen.findByRole('button', { name: '删除草稿' }));
  fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: '删除草稿' }));
  await waitFor(() => expect(writes.at(-1)?.method).toBe('DELETE'));
}

test('工作台仅读取应用选项与当前页摘要，翻页和详情返回保留偏移', async () => {
  prepareHistory(51);
  summaries[0] = { ...summaries[0], sealed: true, publications: [publication, { ...publication, channel: 'preview', active: false }] };
  summaries[50].notesPreview = '';
  await open('workspace');
  await screen.findByText('第 1–50 条，共 51 条');
  expect(screen.getByRole('option', { name: '示例应用' })).toBeTruthy();
  expect(reads('/api/app-options')).toHaveLength(1);
  expect(reads('/api/apps')).toHaveLength(0);
  expect(reads('/api/apps/demo/releases').map(url => Object.fromEntries(url.searchParams))).toEqual([{ offset: '0', limit: '50' }]);
  expect(screen.getByText('版本摘要 0…')).toBeTruthy();
  expect(screen.getByText('stable · 已发布')).toBeTruthy();
  expect(screen.getByText('preview · 已撤回')).toBeTruthy();
  expect(screen.queryByText('2.0.0')).toBeNull();
  expect(screen.getByRole<HTMLButtonElement>('button', { name: '上一页' }).disabled).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: '下一页' }));
  await screen.findByText('第 51–51 条，共 51 条');
  expect(router.state.location.search).toBe('?offset=50');
  expect(screen.getByRole<HTMLButtonElement>('button', { name: '下一页' }).disabled).toBe(true);
  expect(screen.queryByText('原说明')).toBeNull();
  expect(reads('/api/apps/demo/releases/release')).toHaveLength(0);
  fireEvent.click(screen.getByText('没有更新说明'));
  await screen.findByDisplayValue('原说明');
  fireEvent.click(screen.getByRole('button', { name: '示例应用' }));
  await screen.findByText('第 51–51 条，共 51 条');
  expect(router.state.location.search).toBe('?offset=50');
  fireEvent.click(screen.getByRole('button', { name: '上一页' }));
  await screen.findByText('第 1–50 条，共 51 条');
  expect(router.state.location.search).toBe('');
  expect(reads('/api/apps/demo/releases').map(url => url.searchParams.get('offset'))).toEqual(['0', '50']);
});

test('创建应用后更新已缓存的切换选项，切换应用从第一页开始', async () => {
  prepareHistory(51);
  await open('workspace', '?offset=50');
  await screen.findByText('第 51–51 条，共 51 条');
  fireEvent.click(screen.getByRole('link', { name: '应用' }));
  fireEvent.click(await screen.findByRole('button', { name: '创建应用' }));
  const dialog = await screen.findByRole('dialog');
  fireEvent.change(within(dialog).getByRole('textbox', { name: '应用名称' }), { target: { value: '新应用' } });
  fireEvent.change(within(dialog).getByRole('textbox', { name: /应用标识/ }), { target: { value: 'new-app' } });
  fireEvent.click(within(dialog).getByRole('button', { name: '创建应用' }));
  await screen.findByText('准备第一个版本');
  expect(screen.getByRole('option', { name: '新应用' })).toBeTruthy();
  expect(reads('/api/app-options')).toHaveLength(2);
  fireEvent.change(screen.getByRole('combobox', { name: '切换应用' }), { target: { value: 'demo' } });
  await screen.findByText('第 1–50 条，共 51 条');
  expect(router.state.location.search).toBe('');
});

test.each(['缺少当前应用', '保留旧名称'])('应用选项%s时使用当前名称并按名称和标识排序', async scenario => {
  app = { ...app, name: 'Bravo' };
  await open('workspace');
  const options = [{ appId: 'a', name: 'Alpha' }, { appId: 'b', name: 'Bravo' }, { appId: 'z', name: 'Bravo' }];
  if (scenario === '保留旧名称') options.unshift({ appId: app.appId, name: 'A' });
  await act(async () => { query.setQueryData(['app-options'], options); });
  await screen.findByRole('option', { name: 'Alpha' });
  const select = screen.getByRole<HTMLSelectElement>('combobox', { name: '切换应用' });
  expect(select.value).toBe(app.appId);
  expect(select.selectedOptions[0].text).toBe(app.name);
  expect(Array.from(select.options, option => option.value)).toEqual(['a', 'b', 'demo', 'z']);
});

test('删除末页最后一条草稿后回到有效末页并刷新应用计数', async () => {
  prepareHistory(101);
  await open('workspace', '?offset=100');
  query.setQueryData(['apps'], [app]);
  fireEvent.click(await screen.findByText('原说明'));
  await deleteDraft();
  await screen.findByText('第 51–100 条，共 100 条');
  expect(router.state.location.search).toBe('?offset=50');
  expect(router.state.historyAction).toBe('REPLACE');
  expect(screen.getByText('100 个版本')).toBeTruthy();
  expect(query.getQueryState(['apps'])?.isInvalidated).toBe(true);
  expect(reads('/api/apps/demo/releases').map(url => url.searchParams.get('offset'))).toEqual(['100', '100', '50']);
});

test('建稿后列表仍在刷新时直接使用返回的详情，相关计数同步失效', async () => {
  await open('workspace');
  await screen.findByText('原说明');
  query.setQueryData(['apps'], [app]);
  const resume = delayNextResponse('GET', '/api/apps/demo/releases');
  await createDraft();
  expect(router.state.location.pathname).toBe('/apps/demo/releases/created');
  expect(screen.queryByRole('dialog')).toBeNull();
  expect(query.getQueryData(['release', 'demo', 'created'])).toEqual(release);
  expect(reads('/api/apps/demo/releases/created')).toHaveLength(0);
  expect(query.isFetching({ queryKey: ['releases', 'demo', 0, 50] })).toBe(1);
  expect(query.getQueryState(['apps'])?.isInvalidated).toBe(true);
  expect(query.getQueryData<AppView>(['app', 'demo'])?.releaseCount).toBe(2);
  await act(async () => { resume(); });
});

test.each(['保存', '删除'])('%s新草稿后丢弃建稿时尚未返回的旧列表快照', async action => {
  await open('workspace');
  await screen.findByText('原说明');
  const resume = delayNextResponse('GET', '/api/apps/demo/releases');
  const resumeApp = delayNextResponse('GET', '/api/apps/demo');
  await createDraft();
  expect(query.isFetching({ queryKey: ['releases', 'demo'] })).toBe(1);
  expect(query.isFetching({ queryKey: ['app', 'demo'] })).toBe(1);
  if (action === '删除') {
    await deleteDraft();
  } else {
    fireEvent.change(screen.getByRole('textbox', { name: '更新说明' }), { target: { value: '保存后的摘要' } });
    fireEvent.click(screen.getByRole('button', { name: '保存草稿' }));
    await waitFor(() => expect(query.getQueryData<ReleaseView>(['release', 'demo', 'created'])?.revision).toBe(2));
    await screen.findByText('已保存');
    fireEvent.click(screen.getByRole('button', { name: '示例应用' }));
  }
  await screen.findByRole('heading', { name: '版本历史' });
  await act(async () => { resume(); resumeApp(); });
  await waitFor(() => expect(query.isFetching()).toBe(0));
  expect(query.getQueryData<AppView>(['app', 'demo'])?.releaseCount).toBe(summaries.length);
  expect(query.getQueryData(['releases', 'demo', 0, 50])).toMatchObject({ items: summaries, totalCount: summaries.length });
  if (action === '删除') expect(screen.queryByText('3.0.0')).toBeNull();
  else await screen.findByText('保存后的摘要');
});

test('删除草稿后返回应用列表，旧应用列表响应不能恢复删除前的版本数', async () => {
  await open('workspace');
  fireEvent.click(screen.getByRole('link', { name: '应用' }));
  await screen.findByText('1 个版本');
  const resume = delayNextResponse('GET', '/api/apps');
  const oldRead = query.invalidateQueries({ queryKey: ['apps'] });
  await waitFor(() => expect(reads('/api/apps')).toHaveLength(2));
  fireEvent.click(screen.getByRole('link', { name: /示例应用/ }));
  fireEvent.click(await screen.findByText('原说明'));
  await deleteDraft();
  await screen.findByText('准备第一个版本');
  await act(async () => { resume(); await oldRead; });
  expect(query.getQueryState(['apps'])?.isInvalidated).toBe(true);
  fireEvent.click(screen.getByRole('link', { name: '应用' }));
  await screen.findByRole('heading', { name: '应用' });
  await screen.findByText('0 个版本');
});

test('删除成功后立即返回工作台，迟到的计数刷新保留用户后续导航', async () => {
  await open();
  const resume = delayNextResponse('GET', '/api/apps/demo');
  await deleteDraft();
  await screen.findByText('准备第一个版本');
  expect(query.isFetching({ queryKey: ['app', 'demo'] })).toBe(1);
  fireEvent.click(screen.getByRole('link', { name: /Vernext.*应用更新/ }));
  await screen.findByRole('heading', { name: '应用' });
  await act(async () => { resume(); });
  await waitFor(() => expect(query.isFetching()).toBe(0));
  expect(router.state.location.pathname).toBe('/apps');
});

test('删除请求进行中确认离开时等待提交收尾，沿用用户选择的目的地', async () => {
  await open();
  const resume = delayNextResponse('DELETE', '/api/apps/demo/releases/release');
  await deleteDraft();
  vi.mocked(window.confirm).mockReturnValue(true);
  fireEvent.click(screen.getByRole('link', { name: /Vernext.*应用更新/ }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(1));
  expect(router.state.location.pathname).toBe('/apps/demo/releases/release');
  await act(async () => { resume(); });
  await screen.findByRole('heading', { name: '应用' });
  expect(router.state.location.pathname).toBe('/apps');
  expect(writes).toHaveLength(1);
});

test('编辑器已卸载时删除结果只刷新缓存', async () => {
  await open();
  const resume = delayNextResponse('DELETE', '/api/apps/demo/releases/release');
  await deleteDraft();
  cleanup();
  const navigate = vi.spyOn(router, 'navigate');
  await act(async () => { resume(); });
  await waitFor(() => expect(query.getQueryState(['app', 'demo'])?.isInvalidated).toBe(true));
  expect(navigate).not.toHaveBeenCalled();
});

test('后台刷新保留字段及原 revision，冲突不覆盖输入', async () => {
  await open();
  fireEvent.change(screen.getByRole('textbox', { name: '版本号' }), { target: { value: '2.1.0' } });
  release = { ...release, revision: 2, notes: '另一位维护者', rids: ['win-x64', 'linux-x64'] };
  await refresh('release');
  await screen.findByText('服务端版本已改变，当前输入仍保留；保存时将校验原编辑版本。');
  expect((screen.getByRole('textbox', { name: '更新说明' }) as HTMLTextAreaElement).value).toBe('原说明');
  fireEvent.click(screen.getByRole('button', { name: '保存草稿' }));
  await screen.findByText('草稿冲突');
  expect(writes.at(-1)?.body).toMatchObject({ revision: 1, version: '2.1.0', notes: '原说明', rids: ['win-x64'] });
  expect(release.notes).toBe('另一位维护者');
  fireEvent.click(screen.getByRole('button', { name: '重新读取' }));
  await waitFor(() => expect((screen.getByRole('textbox', { name: '更新说明' }) as HTMLTextAreaElement).value).toBe('另一位维护者'));
});

test('未修改的页面随刷新更新，保存锁定字段并采用规范化响应', async () => {
  await open();
  release = { ...release, revision: 2, notes: '服务器新说明' };
  await refresh('release');
  await waitFor(() => expect((screen.getByRole('textbox', { name: '更新说明' }) as HTMLTextAreaElement).value).toBe('服务器新说明'));
  fireEvent.change(screen.getByRole('textbox', { name: '版本号' }), { target: { value: ' 2.1.0 ' } });
  delaySave = true;
  fireEvent.click(screen.getByRole('button', { name: '保存草稿' }));
  await waitFor(() => expect(delayedSave).toBeDefined());
  expect((screen.getByRole('textbox', { name: '更新说明' }) as HTMLTextAreaElement).disabled).toBe(true);
  await act(async () => { release = { ...release, revision: 3, version: '2.1.0' }; delayedSave!(json(release)); });
  await waitFor(() => expect((screen.getByRole('textbox', { name: '版本号' }) as HTMLInputElement).value).toBe('2.1.0'));
  expect((screen.getByRole('button', { name: '保存草稿' }) as HTMLButtonElement).disabled).toBe(true);
});

test('会话后台失败及失效后重登保留草稿，重新登录后仍校验旧基准', async () => {
  await open();
  fireEvent.change(screen.getByRole('textbox', { name: '更新说明' }), { target: { value: '尚未保存的文字' } });
  sessionFailure = true;
  await refresh('session');
  expect((screen.getByRole('textbox', { name: '更新说明' }) as HTMLTextAreaElement).value).toBe('尚未保存的文字');
  sessionFailure = false; authenticated = false;
  await refresh('session');
  expect(screen.queryByRole('textbox', { name: '更新说明' })).toBeNull();
  await screen.findByRole('heading', { name: '登录管理台' });
  release = { ...release, revision: 2, notes: '外部修改' };
  fireEvent.change(screen.getByLabelText('密码'), { target: { value: 'test-password' } });
  fireEvent.click(screen.getByRole('button', { name: '登录' }));
  await waitFor(() => expect((screen.getByRole('textbox', { name: '更新说明' }) as HTMLTextAreaElement).value).toBe('尚未保存的文字'));
  fireEvent.click(screen.getByRole('button', { name: '保存草稿' }));
  await screen.findByText('草稿冲突');
  expect(writes.at(-1)?.body.revision).toBe(1);
});

test('品牌、历史导航与注销共用离开保护', async () => {
  await open();
  fireEvent.change(screen.getByRole('textbox', { name: '更新说明' }), { target: { value: 'draft' } });
  const unload = new Event('beforeunload', { cancelable: true });
  window.dispatchEvent(unload); expect(unload.defaultPrevented).toBe(true);
  fireEvent.click(screen.getByRole('link', { name: /Vernext.*应用更新/ }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(1));
  await act(async () => { await router.navigate(-1); });
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(2));
  fireEvent.click(screen.getByRole('button', { name: '退出' }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(3));
  expect(writes.some(write => write.path === '/api/logout')).toBe(false);
  expect(router.state.location.pathname).toContain('/releases/');
  vi.mocked(window.confirm).mockReturnValue(true);
  fireEvent.click(screen.getByRole('button', { name: '退出' }));
  await screen.findByRole('heading', { name: '登录管理台' });
  expect(document.getElementById('release-notes')).toBeNull();
});

test('发布确认绑定打开时的版本、revision 和归档摘要', async () => {
  await open();
  fireEvent.click(screen.getByRole('button', { name: '发布到 stable' }));
  await screen.findByRole('dialog');
  release = { ...release, revision: 2, version: '2.0.1', artifacts: [{ ...release.artifacts[0], sha256: 'b'.repeat(64) }] };
  await refresh('release');
  await waitFor(() => expect(document.querySelector('h1')?.textContent).toContain('2.0.1'));
  expect(screen.getByRole('dialog').textContent).toContain('2.0.0');
  expect(screen.getByRole('dialog').textContent).toContain('a'.repeat(64));
  fireEvent.click(screen.getByRole('button', { name: '确认发布' }));
  await screen.findByText('草稿冲突');
  expect(writes.at(-1)?.body).toEqual({ revision: 1, isForced: false, expectedArtifacts: [{ rid: 'win-x64', sha256: 'a'.repeat(64) }] });
});

test('修改强制标记使用预览和原修订，未知响应读取实际发布且不重放', async () => {
  release = { ...release, sealed: true, publications: [{ channel: 'stable', active: true, isForced: false, publishedAt: '2026-11-17T00:00:00Z' }] };
  loseForceResponse = true;
  await open();
  fireEvent.click(screen.getByRole('button', { name: '修改强制更新' }));
  await screen.findByText('win-x64：1.5.0 → 2.0.0');
  fireEvent.click(screen.getByRole('button', { name: '确认修改' }));
  await screen.findByText('提交后响应丢失');
  await waitFor(() => expect(document.querySelector('.publication-list')?.textContent).toContain('强制更新'));
  expect(writes).toEqual([{ method: 'PUT', path: '/api/apps/demo/releases/release/publications/stable/forced', body: { revision: 1, isForced: true } }]);
  expect(query.getQueryData<ReleaseView>(['release', 'demo', 'release'])?.revision).toBe(2);
});

test('强制影响预览失败时不允许提交', async () => {
  failImpact = true;
  await open();
  fireEvent.click(screen.getByRole('button', { name: '发布到 stable' }));
  await screen.findByText('影响预览不可用');
  expect((screen.getByRole('button', { name: '确认发布' }) as HTMLButtonElement).disabled).toBe(true);
  expect(writes).toHaveLength(0);
});

test('接入和版本详情优先选择 stable，频道失效时回退到首个有效渠道', async () => {
  app = { ...app, channels: channels('preview', 'stable', 'beta') };
  await open('workspace');
  fireEvent.click(screen.getByRole('tab', { name: '接入' }));
  const select = await screen.findByRole<HTMLSelectElement>('combobox', { name: '接入渠道' });
  expect(select.value).toBe('stable');
  expect(screen.getByText(/using var updater/).textContent).not.toContain('Channel =');
  fireEvent.change(select, { target: { value: 'preview' } });
  expect(screen.getByText(/using var updater/).textContent).toContain('Channel = "preview"');
  app = { ...app, channels: channels('beta', 'preview') };
  await refresh('integration');
  expect(select.value).toBe('preview');
  await act(async () => { await router.navigate('/apps/demo/releases/release'); });
  await screen.findByRole('button', { name: '发布到 stable' });
  await refresh('app');
  await screen.findByRole('button', { name: '发布到 beta' });
  await act(async () => { await router.navigate('/apps/demo'); });
  fireEvent.click(screen.getByRole('tab', { name: '接入' }));
  expect((await screen.findByRole<HTMLSelectElement>('combobox', { name: '接入渠道' })).value).toBe('beta');
  expect(screen.getByText(/using var updater/).textContent).toContain('Channel = "beta"');
});

test('应用设置保留旧基准，冲突可重新读取，保存后刷新接入缓存', async () => {
  await open('workspace');
  fireEvent.click(screen.getByRole('tab', { name: '接入' }));
  expect((await screen.findByRole<HTMLSelectElement>('combobox', { name: '接入渠道' })).value).toBe('stable');
  fireEvent.click(screen.getByRole('tab', { name: '设置' }));
  const name = await screen.findByRole<HTMLInputElement>('textbox', { name: '应用名称' });
  fireEvent.change(name, { target: { value: '本地名称' } });
  app = { ...app, name: '远端名称', concurrencyStamp: 'remote-stamp' };
  await refresh('app');
  expect(name.value).toBe('本地名称');
  fireEvent.click(screen.getByRole('button', { name: '保存设置' }));
  await screen.findByText('应用设置已被修改。重新读取会用服务端设置替换当前输入。');
  expect(writes.at(-1)?.body).toEqual({ name: '本地名称', channels: ['stable'], concurrencyStamp: 'base-stamp' });
  expect(name.value).toBe('本地名称');
  fireEvent.click(screen.getByRole('button', { name: '重新读取' }));
  await waitFor(() => expect(name.value).toBe('远端名称'));
  expect(writes).toHaveLength(1);
  fireEvent.change(name, { target: { value: '  已更新  ' } });
  fireEvent.change(screen.getByRole('textbox', { name: /渠道/ }), { target: { value: 'preview,beta' } });
  fireEvent.click(screen.getByRole('button', { name: '保存设置' }));
  await screen.findByText('已保存');
  expect(name.value).toBe('已更新');
  expect(screen.getByRole('option', { name: '已更新' })).toBeTruthy();
  expect(writes.at(-1)?.body).toEqual({ name: '  已更新  ', channels: ['preview', 'beta'], concurrencyStamp: 'remote-stamp' });
  fireEvent.click(screen.getByRole('tab', { name: '接入' }));
  await waitFor(() => expect(screen.getByText(/using var updater/).textContent).toContain('Channel = "preview"'));
  expect(window.confirm).not.toHaveBeenCalled();
});

test('应用设置未保存时保护页内切换和路由，确认放弃后回到已保存状态', async () => {
  await open('workspace');
  fireEvent.click(screen.getByRole('tab', { name: '设置' }));
  fireEvent.change(await screen.findByRole('textbox', { name: '应用名称' }), { target: { value: '草稿名称' } });
  fireEvent.click(screen.getByRole('tab', { name: '接入' }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(1));
  expect(screen.getByRole('tab', { name: '设置' }).getAttribute('aria-selected')).toBe('true');
  fireEvent.click(screen.getByRole('link', { name: /Vernext.*应用更新/ }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(2));
  expect(router.state.location.pathname).toBe('/apps/demo');
  vi.mocked(window.confirm).mockReturnValue(true);
  fireEvent.click(screen.getByRole('tab', { name: '接入' }));
  await screen.findByRole('heading', { name: '接入配置' });
  fireEvent.click(screen.getByRole('tab', { name: '设置' }));
  expect((await screen.findByRole<HTMLInputElement>('textbox', { name: '应用名称' })).value).toBe('示例应用');
  expect(writes).toHaveLength(0);
});

test('远端封存后展示只读内容，复制本地输入仍受保护，明确放弃后可直接离开', async () => {
  await open();
  const writeText = vi.fn().mockResolvedValue(undefined);
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
  onTestFinished(() => { Reflect.deleteProperty(navigator, 'clipboard'); });
  fireEvent.change(screen.getByRole('textbox', { name: '版本号' }), { target: { value: '2.1.0' } });
  fireEvent.change(screen.getByRole('textbox', { name: '更新说明' }), { target: { value: '未保存的本地说明' } });
  release = { ...release, sealed: true, notes: '已封存的服务端说明', revision: 2, publications: [publication] };
  await refresh('release');
  const notice = await screen.findByRole('region', { name: '封存前的未保存修改' });
  const version = screen.getByRole<HTMLInputElement>('textbox', { name: '版本号' });
  expect(version.value).toBe('2.0.0');
  expect(version.readOnly).toBe(true);
  expect(screen.getByText('已封存的服务端说明')).toBeTruthy();
  expect(screen.queryByRole('button', { name: '保存草稿' })).toBeNull();
  fireEvent.click(within(notice).getByRole('button', { name: '复制未保存的输入' }));
  await waitFor(() => expect(writeText).toHaveBeenCalledWith('2.1.0\nwin-x64\n\n未保存的本地说明'));
  expect(window.dispatchEvent(new Event('beforeunload', { cancelable: true }))).toBe(false);
  fireEvent.click(within(notice).getByRole('button', { name: '放弃本地输入' }));
  expect(screen.queryByRole('region', { name: '封存前的未保存修改' })).toBeNull();
  expect(window.dispatchEvent(new Event('beforeunload', { cancelable: true }))).toBe(true);
  fireEvent.click(screen.getByRole('button', { name: '示例应用' }));
  await screen.findByRole('tab', { name: '设置' });
  expect(window.confirm).not.toHaveBeenCalled();
});

test('远端封存后取消导航和注销都保留本地输入，确认后才注销', async () => {
  await open();
  fireEvent.change(screen.getByRole('textbox', { name: '更新说明' }), { target: { value: '仅保存在本地' } });
  release = { ...release, sealed: true, revision: 2, publications: [publication] };
  await refresh('release');
  await screen.findByRole('region', { name: '封存前的未保存修改' });
  fireEvent.click(screen.getByRole('button', { name: '示例应用' }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(1));
  expect(router.state.location.pathname).toBe('/apps/demo/releases/release');
  fireEvent.click(screen.getByRole('button', { name: '退出' }));
  await waitFor(() => expect(window.confirm).toHaveBeenCalledTimes(2));
  expect(writes.some(write => write.path === '/api/logout')).toBe(false);
  expect(screen.getByText('仅保存在本地')).toBeTruthy();
  vi.mocked(window.confirm).mockReturnValue(true);
  fireEvent.click(screen.getByRole('button', { name: '退出' }));
  await screen.findByRole('heading', { name: '登录管理台' });
  expect(writes.filter(write => write.path === '/api/logout')).toHaveLength(1);
});

test('撤回需要确认并使用弹窗中核对的渠道和 revision', async () => {
  release = { ...release, sealed: true, publications: [publication] };
  await open();
  fireEvent.click(screen.getByRole('button', { name: '撤回发布' }));
  let dialog = await screen.findByRole('dialog', { name: '撤回发布' });
  expect(dialog.textContent).toContain('stable');
  expect(dialog.textContent).toContain('2.0.0');
  fireEvent.click(within(dialog).getByRole('button', { name: '取消' }));
  expect(writes).toHaveLength(0);
  fireEvent.click(screen.getByRole('button', { name: '撤回发布' }));
  dialog = await screen.findByRole('dialog');
  fireEvent.click(within(dialog).getByRole('button', { name: '确认撤回' }));
  await waitFor(() => expect(screen.queryByRole('button', { name: '撤回发布' })).toBeNull());
  expect(writes).toEqual([{ method: 'DELETE', path: '/api/apps/demo/releases/release/publications/stable', body: {} }]);
  expect(transport.mock.calls.some(([request]) =>
    request.method === 'DELETE' && new URL(request.url).searchParams.get('revision') === '1')).toBe(true);
});

test('确认离开上传页面时取消请求并等待收尾，再执行导航', async () => {
  let aborted = false;
  let sent = false;
  class PendingUpload {
    upload = {};
    onabort?: () => void;
    onloadend?: () => void;
    open() {}
    setRequestHeader() {}
    send() { sent = true; }
    abort() { aborted = true; this.onabort?.(); this.onloadend?.(); }
  }
  const previous = globalThis.XMLHttpRequest;
  vi.stubGlobal('XMLHttpRequest', PendingUpload);
  try {
    await open();
    const input = document.querySelector('input[type="file"]')!;
    fireEvent.change(input, { target: { files: [new File(['PK'], 'app.zip')] } });
    await waitFor(() => expect(sent).toBe(true));
    vi.mocked(window.confirm).mockReturnValue(true);
    fireEvent.click(screen.getByRole('link', { name: /Vernext.*应用更新/ }));
    await screen.findByRole('heading', { name: '应用' });
    expect(aborted).toBe(true);
    expect(document.querySelector('.upload-progress')).toBeNull();
  } finally { vi.stubGlobal('XMLHttpRequest', previous); }
});
