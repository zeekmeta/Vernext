import { useState } from 'react';
import { ArrowRight } from 'lucide-react';
import { api, unwrap } from '../api';
import { ThemeMenu } from '../theme';
import { Button } from './ui/button';
import { ErrorNotice } from './RequestState';

// 初始化与登录使用同一表单，完成后由 App 重新获取会话及 CSRF 令牌。
export function AuthForm({ initialized, onDone }: { initialized: boolean; onDone: () => Promise<void> }) {
  const [username, setUsername] = useState('admin');
  const [password, setPassword] = useState('');
  const [setupToken, setSetupToken] = useState(() => new URLSearchParams(location.search).get('setup') ?? '');
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return <div className="auth-shell"><div className="auth-theme"><ThemeMenu /></div><div className="auth-layout">
    <aside className="auth-aside"><p className="eyebrow">VERNEXT / RELEASE CONSOLE</p><h2>把每一次发布，<br />交给清晰的流程。</h2><p>从应用身份到归档发布，所有版本状态保持在同一个工作台。</p><div className="auth-steps"><div className="auth-step"><span>01</span><div><strong>连接应用</strong><small>建立可信的更新身份</small></div></div><div className="auth-step"><span>02</span><div><strong>准备版本</strong><small>校验平台归档和说明</small></div></div><div className="auth-step"><span>03</span><div><strong>发布渠道</strong><small>让客户端取得已签名版本</small></div></div></div></aside>
    <section className="auth-panel">
    <img className="auth-mark" src="vernext.svg" alt="" /><p className="eyebrow">{initialized ? 'WELCOME BACK' : 'FIRST RUN'}</p>
    <h1>{initialized ? '登录管理台' : '设置管理员账号'}</h1>
    <p className="muted">{initialized ? '继续管理版本、发布渠道和应用接入。' : '完成一次初始化，开始管理应用更新。'}</p>
    <form onSubmit={async event => {
      event.preventDefault(); setBusy(true); setError(null);
      try {
        if (initialized) await unwrap(api.POST('/api/login', { body: { username, password } }));
        else await unwrap(api.POST('/api/setup', { body: { token: setupToken, username, password } }));
        await onDone();
      } catch (failure) { setError(failure); } finally { setBusy(false); }
    }}>
      {!initialized && <label>初始化令牌<input value={setupToken} onChange={e => setSetupToken(e.target.value)} required autoComplete="off" /><small>使用服务控制台显示的初始化入口。</small></label>}
      <label>账号<input value={username} onChange={e => setUsername(e.target.value)} required autoComplete="username" maxLength={100} /></label>
      <label>密码<input type="password" value={password} onChange={e => setPassword(e.target.value)} required minLength={initialized ? undefined : 10} autoComplete={initialized ? 'current-password' : 'new-password'} /></label>
      <ErrorNotice error={error} /><Button disabled={busy} className="full-width">{busy ? '正在连接…' : initialized ? '登录' : '完成初始化'}<ArrowRight size={16} /></Button>
    </form><p className="auth-footer">Vernext Server · 同源管理台</p>
  </section></div></div>;
}
