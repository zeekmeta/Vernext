import { useState, type FormEvent } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate } from 'react-router-dom';
import { Box, CheckCircle2, ChevronRight, Plus, Search } from 'lucide-react';
import { api, unwrap } from '../api';
import { Button } from '../components/ui/button';
import { Dialog } from '../components/ui/dialog';
import { ErrorNotice, Loading } from '../components/RequestState';
import { useAuthenticated } from '../session';

// 应用列表、搜索与创建共用此路由；成功创建后进入对应应用工作台。
export function AppsPage() {
  const authenticated = useAuthenticated();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const apps = useQuery({ queryKey: ['apps'], queryFn: () => unwrap(api.GET('/api/apps')) });
  const [search, setSearch] = useState('');
  const [open, setOpen] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const create = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault(); setError(null); setBusy(true);
    const values = new FormData(event.currentTarget);
    try {
      const created = await unwrap(api.POST('/api/apps', { body: { appId: String(values.get('appId')), name: String(values.get('name')), channels: ['stable', 'preview'] } }));
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['apps'] }),
        queryClient.invalidateQueries({ queryKey: ['app-options'] }),
      ]);
      setOpen(false); navigate('/apps/' + created.appId);
    } catch (failure) { setError(failure); } finally { setBusy(false); }
  };
  const visibleApps = apps.data?.filter(app => `${app.name} ${app.appId}`.toLocaleLowerCase().includes(search.trim().toLocaleLowerCase())) ?? [];
  return <>
    <div className="page-heading"><div><p className="eyebrow">工作台</p><h1>应用</h1><p className="muted">管理应用身份、发布渠道和版本状态。</p></div>
      <Button onClick={() => setOpen(true)}><Plus size={17} />创建应用</Button></div>
    <ErrorNotice error={apps.error} retry={() => void apps.refetch()} />
    {apps.isPending ? <Loading /> : apps.isError ? null : apps.data?.length === 0 ? <div className="empty empty-apps"><div className="empty-mark"><Box size={25} /></div><div className="empty-copy"><p className="eyebrow">开始发布</p><h2>先接入一个应用</h2><p>创建应用身份后，就可以上传版本并发布到渠道。</p></div><div className="empty-action"><span>第一步</span><Button onClick={() => setOpen(true)}><Plus size={16} />创建第一个应用</Button></div></div>
      : <><div className="list-toolbar"><label className="search-field"><Search size={16} aria-hidden /><span className="sr-only">搜索应用</span><input value={search} onChange={event => setSearch(event.target.value)} placeholder="搜索名称或标识" /></label><span className="list-count">{visibleApps.length} 个应用</span></div>{visibleApps.length ? <div className="app-list">{visibleApps.map(app => <Link key={app.appId} to={'/apps/' + app.appId} className="app-row">
        <div className="app-icon"><Box size={23} /></div><div className="app-title"><div className="app-name-line"><h2>{app.name}</h2><span className="app-state"><CheckCircle2 size={13} />{app.releaseCount ? '已配置' : '待发布'}</span></div><code>{app.appId}</code></div>
        <div className="app-channels">{app.channels.map(channel => <div key={channel.name}><span className="channel-name">{channel.name}</span>
          <span>{channel.targets.length ? [...new Set(channel.targets.map(target => target.version))].join(' / ') : '尚未发布'}</span></div>)}</div>
        <span className="muted">{app.releaseCount} 个版本</span><ChevronRight size={18} />
      </Link>)}</div> : <div className="empty compact"><Search size={28} /><h2>没有匹配的应用</h2><p>换一个名称或标识试试。</p><Button variant="outline" onClick={() => setSearch('')}>清除搜索</Button></div>}</>}
    <Dialog open={open && authenticated} onOpenChange={setOpen} title="创建应用" description="应用标识用于客户端接入，名称可以随时修改。">
      <form onSubmit={create}><label>应用名称<input name="name" placeholder="例如：桌面工作台" required maxLength={100} /></label>
        <label>应用标识<input name="appId" placeholder="desktop-workspace" required pattern="[a-z0-9]([a-z0-9]|-)*" maxLength={80} /><small>使用小写字母、数字和横线。</small></label>
        <p className="muted">初始渠道：stable、preview</p><ErrorNotice error={error} /><div className="actions"><Button type="button" variant="outline" onClick={() => setOpen(false)}>取消</Button><Button disabled={busy}>创建应用</Button></div>
      </form>
    </Dialog>
  </>;
}
