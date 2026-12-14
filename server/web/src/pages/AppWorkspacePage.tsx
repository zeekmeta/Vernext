import { useEffect, useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { ArrowRight, ChevronRight, KeyRound, Plus, Upload } from 'lucide-react';
import { api, ApiError, appParams, unwrap, type AppView } from '../api';
import { resolveChannel } from '../channels';
import { date, splitList } from '../format';
import { Button } from '../components/ui/button';
import { Dialog } from '../components/ui/dialog';
import { CopyValue } from '../components/CopyValue';
import { ErrorNotice, Loading } from '../components/RequestState';
import { RidPicker, ridSelection, selectedRids } from '../components/RidPicker';
import { useAuthenticated } from '../session';
import { useLeavePage, usePageLeaveGuard } from '../NavigationGuard';

// 工作台持有应用上下文；版本、接入和设置是它的页内内容，不建立另一层路由或状态仓库。
export function AppWorkspacePage() {
  const { appId = '' } = useParams();
  return <AppWorkspace key={appId} appId={appId} />;
}

const appOrder = new Intl.Collator('zh-CN');

function AppWorkspace({ appId }: { appId: string }) {
  const options = useQuery({ queryKey: ['app-options'], queryFn: () => unwrap(api.GET('/api/app-options')) });
  const current = useQuery({ queryKey: ['app', appId], queryFn: () => unwrap(api.GET('/api/apps/{appId}', { params: appParams(appId) })) });
  const appOptions = useMemo(() => {
    const app = current.data;
    if (!app) return [];
    // 新建或改名后选项缓存可能滞后，当前项始终与工作台标题一致。
    const items = (options.data ?? []).filter(item => item.appId !== app.appId);
    items.push({ appId: app.appId, name: app.name });
    return items.sort((a, b) => appOrder.compare(a.name, b.name) || appOrder.compare(a.appId, b.appId));
  }, [current.data, options.data]);
  const navigate = useNavigate();
  const leave = useLeavePage();
  const [tab, setTab] = useState('versions');
  if (current.isPending) return <Loading />;
  if (!current.data) return <ErrorNotice error={current.error} retry={() => void current.refetch()} />;
  const app = current.data;
  return <>
    <div className="breadcrumbs"><Link to="/apps">应用</Link><ChevronRight size={14} /><select aria-label="切换应用" value={appId} onChange={e => navigate('/apps/' + e.target.value)}>
      {appOptions.map(item => <option key={item.appId} value={item.appId}>{item.name}</option>)}</select></div>
    <ErrorNotice error={options.error} retry={() => void options.refetch()} />
    <div className="page-heading"><div><p className="eyebrow">应用工作台</p><h1>{app.name}</h1><div className="heading-meta"><code>{app.appId}</code><span>{app.channels.length} 个发布渠道</span><span>{app.releaseCount} 个版本</span></div></div></div>
    <div className="tabs" role="tablist" aria-label="应用工作台">{[['versions', '版本'], ['integration', '接入'], ['settings', '设置']].map(([value, label]) =>
      <button key={value} role="tab" aria-selected={tab === value} className={tab === value ? 'active' : ''} onClick={async () => {
        if (tab !== value && await leave()) setTab(value);
      }}>{label}</button>)}</div>
    {tab === 'versions' ? <Versions app={app} /> : tab === 'integration' ? <Integration appId={appId} />
      : <AppSettings app={app} readLatest={async () => (await current.refetch({ throwOnError: true })).data!} />}
  </>;
}

const limit = 50;
const pageSearch = (offset: number) => offset > 0 ? `?offset=${offset}` : '';

function Versions({ app }: { app: AppView }) {
  const authenticated = useAuthenticated();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [search, setSearch] = useSearchParams();
  const requested = Number(search.get('offset'));
  // 地址栏只接受服务端 int 范围内的整页偏移，详情链接沿用当前页。
  const offset = requested > 0 && requested <= 2_147_483_647 && requested % limit === 0 ? requested : 0;
  const detailPath = (id: string) => `/apps/${app.appId}/releases/${id}${pageSearch(offset)}`;
  const releases = useQuery({
    queryKey: ['releases', app.appId, offset, limit],
    queryFn: () => unwrap(api.GET('/api/apps/{appId}/releases', { params: { ...appParams(app.appId), query: { offset, limit } } })),
  });
  const page = releases.data;
  const beyondLastPage = page && !page.items.length && page.totalCount > 0 && offset > 0;
  useEffect(() => {
    // 删除末页最后一条草稿后，用最新总数纠正偏移，避免浏览器后退再次落到空页。
    if (beyondLastPage && !releases.isFetching) {
      setSearch(pageSearch(Math.floor((page.totalCount - 1) / limit) * limit), { replace: true });
    }
  }, [beyondLastPage, page, releases.isFetching, setSearch]);
  const [open, setOpen] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [newRids, setNewRids] = useState(() => ridSelection(['win-x64']));
  return <>
    <div className="section-intro"><div><p className="eyebrow">发布轨道</p><p className="muted">按渠道查看当前对外可见的版本。</p></div><span className="summary-chip">{app.channels.length} 个渠道</span></div>
    <div className="channel-strip">{app.channels.map(channel => <section key={channel.name}>
      <div className="channel-heading"><span className="status-dot" data-active={channel.targets.length > 0} /><h2>{channel.name}</h2><span className="muted">{channel.name === 'stable' ? '正式发布' : channel.name === 'preview' ? '预览发布' : '发布渠道'}</span></div>
      {channel.targets.length ? channel.targets.map(target => <Link key={target.rid} to={detailPath(target.releaseId)} className="channel-target"><strong>{target.version}</strong><code>{target.rid}</code><ArrowRight size={15} /></Link>)
        : <p className="muted">尚未发布版本</p>}
    </section>)}</div>
    <div className="section-heading"><div><h2>版本历史</h2><p className="muted">草稿可编辑，已发布版本需要修改时请创建新版本。</p></div><Button onClick={() => setOpen(true)}><Plus size={16} />新建版本</Button></div>
    <ErrorNotice error={releases.error} retry={() => void releases.refetch()} />
    {releases.isPending || beyondLastPage ? <Loading /> : !page ? null : !page.items.length ? <div className="empty compact"><Upload size={28} /><h2>准备第一个版本</h2><p>新建草稿并上传完整归档，确认后发布。</p><Button onClick={() => setOpen(true)}>新建版本</Button></div>
      : <><nav className="list-toolbar" aria-label="版本分页">
        <span className="list-count" role="status">第 {offset + 1}–{offset + page.items.length} 条，共 {page.totalCount} 条</span>
        <div className="actions">
          <Button variant="outline" disabled={offset === 0} onClick={() => setSearch(pageSearch(offset - limit))}>上一页</Button>
          <Button variant="outline" disabled={!page.hasMore} onClick={() => setSearch(pageSearch(offset + limit))}>下一页</Button>
        </div>
      </nav>
      <div className="release-table"><div className="release-row table-head"><span>版本 / 说明</span><span>目标平台</span><span>发布状态</span><span>创建时间</span><span /></div>
        {page.items.map(release => <Link key={release.id} to={detailPath(release.id)} className="release-row">
          <div><strong className="mono">{release.version}</strong><p className="truncate muted">{release.notesPreview || '没有更新说明'}</p></div>
          <div className="pills">{release.rids.map(rid => <code key={rid}>{rid}</code>)}</div>
          <div className="pills">{release.sealed ? release.publications.map(publication => <span key={publication.channel} className={'badge ' + (publication.active ? 'success' : '')}>{publication.channel} · {publication.active ? '已发布' : '已撤回'}</span>) : <span className="badge">草稿</span>}</div>
          <span className="muted">{date(release.createdAt)}</span><ChevronRight size={17} />
        </Link>)}</div></>}
    <Dialog open={open && authenticated} onOpenChange={setOpen} title="新建版本" description="填写版本及本次计划发布的平台；下一步上传各平台归档。">
      <form onSubmit={async event => {
        event.preventDefault();
        if (!selectedRids(newRids).length || busy) return;
        setBusy(true); setError(null);
        const values = new FormData(event.currentTarget);
        try {
          const draft = await unwrap(api.POST('/api/apps/{appId}/releases', { params: appParams(app.appId), body: {
            version: String(values.get('version')), notes: '', rids: selectedRids(newRids) } }));
          // 建稿响应已包含完整详情，列表和版本计数在后台刷新。
          queryClient.setQueryData(['release', app.appId, draft.id], draft);
          void queryClient.invalidateQueries({ queryKey: ['releases', app.appId] });
          void queryClient.invalidateQueries({ queryKey: ['app', app.appId] });
          void queryClient.invalidateQueries({ queryKey: ['apps'] });
          setOpen(false);
          navigate(detailPath(draft.id));
        } catch (failure) { setError(failure); } finally { setBusy(false); }
      }}><label>版本号<input name="version" placeholder="1.0.0" required maxLength={128} /></label>
        <RidPicker value={newRids} onChange={setNewRids} disabled={busy} />
        <ErrorNotice error={error} /><div className="actions"><Button variant="outline" type="button" onClick={() => setOpen(false)}>取消</Button><Button disabled={busy || !selectedRids(newRids).length}>创建草稿</Button></div>
      </form>
    </Dialog>
  </>;
}

function Integration({ appId }: { appId: string }) {
  const queryClient = useQueryClient();
  const integration = useQuery({ queryKey: ['integration', appId], queryFn: () => unwrap(api.GET('/api/apps/{appId}/integration', { params: appParams(appId) })) });
  const tokens = useQuery({ queryKey: ['tokens', appId], queryFn: () => unwrap(api.GET('/api/apps/{appId}/tokens', { params: appParams(appId) })) });
  const [created, setCreated] = useState<string | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const [selectedChannel, setSelectedChannel] = useState('');
  if (integration.isPending) return <Loading />;
  if (!integration.data) return <ErrorNotice error={integration.error} retry={() => void integration.refetch()} />;
  const data = integration.data;
  const channel = resolveChannel(data.channels, selectedChannel);
  const channelOption = channel && channel !== 'stable' ? `    Channel = "${channel}",\n` : '';
  const publicKey = data.publicKeyPem.trim().split(/\r?\n/).map(line => `    ${line}`).join('\n');
  const snippet = `using Vernext;\n\nusing var updater = UpdateManager.Create(new UpdateOptions\n{\n    ServiceAddress = new Uri("${data.serviceAddress}"),\n    ApplicationId = "${data.appId}",\n${channelOption}    PublicKeyPem = """\n${publicKey}\n    """\n});\n\nvar candidate = await updater.CheckAsync();`;
  return <div className="integration-grid"><section className="integration-main"><div className="section-heading"><div><p className="eyebrow">客户端</p><h2>接入配置</h2><p className="muted">配置应用身份和可信公钥，即可检查更新。</p></div><CopyValue text={snippet} label="复制接入代码" /></div>
    <label>接入渠道<select value={channel} onChange={e => setSelectedChannel(e.target.value)}>{data.channels.map(name => <option key={name}>{name}</option>)}</select></label>
    <div className="code-heading"><span>UpdateManager 配置</span><span className="muted">C#</span></div><pre className="code-block">{snippet}</pre><p className="muted">检查、准备和提交由应用在合适时机调用；提交前完成业务保存与关闭确认。</p>
    <div className="section-heading key-heading"><div><p className="eyebrow">信任根</p><h2>应用发布公钥</h2></div><CopyValue text={data.publicKeyPem} /></div><pre className="code-block key-block">{data.publicKeyPem}</pre></section>
    <section className="surface integration-side"><div className="side-icon"><KeyRound size={19} /></div><p className="eyebrow">发布工具</p><h2>连接信息</h2><p className="muted">服务器地址和发布令牌用于 Publisher 或 CI，不交给终端应用。</p><div className="integration-service"><span className="muted">服务地址</span><code className="breakable">{data.serviceAddress}</code></div>
      <form onSubmit={async event => {
        event.preventDefault(); setError(null); setBusy(true);
        const values = new FormData(event.currentTarget);
        try {
          const token = await unwrap(api.POST('/api/apps/{appId}/tokens', { params: appParams(appId), body: { name: String(values.get('name')) } }));
          setCreated(token.token); await queryClient.invalidateQueries({ queryKey: ['tokens', appId] });
        } catch (failure) { setError(failure); } finally { setBusy(false); }
      }}><label>令牌名称<input name="name" placeholder="本机发布工具" required maxLength={100} /></label><Button disabled={busy}>创建发布令牌</Button></form>
      <ErrorNotice error={error ?? tokens.error} />{created && <div className="notice"><strong>请保存令牌，仅显示这一次。</strong><pre className="breakable">{created}</pre><CopyValue text={created} /></div>}
      <div className="token-list">{tokens.data?.map(token => <div key={token.id}><div><strong>{token.name}</strong><small>{token.revoked ? '已撤销' : '可用'}</small></div>
        {!token.revoked && <Button variant="ghost" disabled={busy} onClick={async () => {
          setBusy(true); setError(null);
          try { await unwrap(api.DELETE('/api/apps/{appId}/tokens/{tokenId}', { params: { path: { appId, tokenId: token.id } } })); await queryClient.invalidateQueries({ queryKey: ['tokens', appId] }); }
          catch (failure) { setError(failure); } finally { setBusy(false); }
        }}>撤销</Button>}</div>)}</div>
    </section></div>;
}

const settingsFrom = (base: AppView) => ({ base, name: base.name, channels: base.channels.map(channel => channel.name).join(' ') });
const settingsChanged = ({ base, name, channels }: ReturnType<typeof settingsFrom>) =>
  name !== base.name || channels !== base.channels.map(channel => channel.name).join(' ');

function AppSettings({ app, readLatest }: { app: AppView; readLatest: () => Promise<AppView> }) {
  const queryClient = useQueryClient();
  const authenticated = useAuthenticated();
  const [settings, setSettings] = useState(() => settingsFrom(app));
  const [error, setError] = useState<unknown>(null);
  const [saved, setSaved] = useState(false);
  const [busy, setBusy] = useState(false);
  const operation = useRef<Promise<void> | null>(null);
  const { base, name, channels } = settings;
  const dirty = settingsChanged(settings);
  useEffect(() => {
    setSettings(current => current.base === app || settingsChanged(current) ? current : settingsFrom(app));
  }, [app, dirty]);
  usePageLeaveGuard(dirty || busy, async () => { await operation.current; });
  const conflict = error instanceof ApiError && error.status === 409 && error.code === 'app_changed';
  const perform = (action: () => Promise<void>) => {
    if (!authenticated || operation.current) return;
    setBusy(true); setError(null); setSaved(false);
    operation.current = action().catch(setError).finally(() => { operation.current = null; setBusy(false); });
  };
  return <section className="surface settings-form"><div className="section-heading"><div><p className="eyebrow">配置</p><h2>应用设置</h2><p className="muted">已有发布记录的渠道保留，应用标识固定。</p></div></div><form onSubmit={event => {
    event.preventDefault();
    if (!dirty) return;
    perform(async () => {
      const changed = await unwrap(api.PATCH('/api/apps/{appId}', {
        params: appParams(app.appId), body: { name, channels: splitList(channels), concurrencyStamp: base.concurrencyStamp },
      }));
      await queryClient.cancelQueries({ queryKey: ['app', app.appId] });
      queryClient.setQueryData(['app', app.appId], changed);
      setSettings(settingsFrom(changed));
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['apps'] }),
        queryClient.invalidateQueries({ queryKey: ['app-options'] }),
        queryClient.invalidateQueries({ queryKey: ['integration', app.appId] }),
      ]);
      setSaved(true);
    });
  }}><label>应用名称<input value={name} disabled={busy} onChange={e => { setSaved(false); setSettings({ ...settings, name: e.target.value }); }} required maxLength={100} /></label>
    <label>应用标识<input value={app.appId} readOnly /></label><label>渠道<input value={channels} disabled={busy} onChange={e => { setSaved(false); setSettings({ ...settings, channels: e.target.value }); }} required /><small>用空格或逗号分隔。</small></label>
    {conflict ? <ErrorNotice error={new Error('应用设置已被修改。重新读取会用服务端设置替换当前输入。')}
      retry={() => perform(async () => setSettings(settingsFrom(await readLatest())))} /> : <ErrorNotice error={error} />}
    {saved && <p className="success-text" role="status">已保存</p>}<Button disabled={busy || !dirty}>保存设置</Button></form></section>;
}
