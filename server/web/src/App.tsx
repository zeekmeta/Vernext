import { useEffect, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, Outlet, useNavigate } from 'react-router-dom';
import type { Middleware } from 'openapi-fetch';
import { Settings } from 'lucide-react';
import { api, setCsrf, unwrap } from './api';
import { ThemeMenu } from './theme';
import { NavigationGuard, useLeavePage } from './NavigationGuard';
import { Authenticated } from './session';
import { Button } from './components/ui/button';
import { AuthForm } from './components/AuthForm';
import { ErrorNotice, Loading } from './components/RequestState';
import { SystemSettings } from './components/SystemSettings';

// 会话外壳保留当前页面实例；草稿不转移到全局缓存或浏览器持久存储。
export function App() {
  return <NavigationGuard><SessionShell /></NavigationGuard>;
}

function SessionShell() {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const leave = useLeavePage();
  const session = useQuery({ queryKey: ['session'], queryFn: async () => {
    const value = await unwrap(api.GET('/api/session'));
    setCsrf(value.csrfToken);
    return value;
  }, staleTime: 0 });
  const [retained, setRetained] = useState(false);
  const [systemOpen, setSystemOpen] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const authenticated = session.data?.authenticated === true;
  useEffect(() => { if (authenticated) setRetained(true); }, [authenticated]);
  useEffect(() => {
    const middleware: Middleware = { onResponse({ response }) {
      if (response.status === 401) void queryClient.invalidateQueries({ queryKey: ['session'] });
    } };
    api.use(middleware);
    return () => api.eject(middleware);
  }, [queryClient]);
  if (!retained && !session.data) return session.isPending ? <Loading />
    : <main className="container"><ErrorNotice error={session.error} retry={() => void session.refetch()} /></main>;

  return <>
    {!authenticated && session.data && <AuthForm initialized={session.data.initialized} onDone={async () => {
      const restored = await session.refetch();
      if (!restored.data?.authenticated || restored.isError) throw new Error('尚未恢复会话，请重试。');
      await queryClient.invalidateQueries({ predicate: query => query.queryKey[0] !== 'session' });
      if (!retained) navigate('/apps', { replace: true });
    }} />}
    <Authenticated.Provider value={authenticated}>
      <div hidden={!authenticated}>
        {(retained || authenticated) && <>
          <header className="topbar"><div className="topbar-inner">
            <Link className="brand" to="/apps"><img src="vernext.svg" alt="" /><span>Vernext</span><span className="brand-caption">应用更新</span></Link>
            <div className="topbar-actions"><span className="service-pill"><span className="service-dot" />{session.isError ? '连接异常' : '服务在线'}</span><ThemeMenu /><button className="icon-button" title="系统设置" aria-label="系统设置" onClick={() => setSystemOpen(true)}><Settings size={19} /></button>
              <span className="username">{session.data?.username}</span><Button variant="ghost" onClick={async () => {
                if (!await leave()) return;
                try {
                  await unwrap(api.POST('/api/logout'));
                  setRetained(false);
                  setSystemOpen(false);
                  queryClient.setQueryData(['session'], { ...session.data, authenticated: false, username: null });
                  queryClient.removeQueries({ predicate: query => query.queryKey[0] !== 'session' });
                  await session.refetch();
                } catch (failure) { setError(failure); }
              }}>退出</Button></div>
          </div></header>
          <main className="container"><ErrorNotice error={session.error} retry={() => void session.refetch()} /><ErrorNotice error={error} /><Outlet /></main>
          <SystemSettings open={systemOpen && authenticated} close={() => setSystemOpen(false)} />
        </>}
      </div>
    </Authenticated.Provider>
  </>;
}
