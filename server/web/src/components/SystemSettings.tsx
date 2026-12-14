import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ExternalLink } from 'lucide-react';
import { api, unwrap } from '../api';
import { Button } from './ui/button';
import { Dialog } from './ui/dialog';
import { ErrorNotice } from './RequestState';

// 全局设置以抽屉展示，页面查询和表单状态仍由此组件自己持有。
export function SystemSettings({ open, close }: { open: boolean; close: () => void }) {
  const queryClient = useQueryClient();
  const system = useQuery({ queryKey: ['system'], queryFn: () => unwrap(api.GET('/api/system')), enabled: open });
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  return <Dialog open={open} onOpenChange={value => { if (!value) close(); }} title="系统设置" drawer>
    <ErrorNotice error={error ?? system.error} />{system.data && <><h3>运行信息</h3><dl className="confirmation"><dt>服务版本</dt><dd>{system.data.version}</dd><dt>数据目录</dt><dd className="breakable mono">{system.data.dataDirectory}</dd></dl>
      <p className="muted">备份时停止服务并复制完整数据目录，保留应用签名身份。</p></>}
    <h3>管理员账号</h3><form onSubmit={async event => {
      event.preventDefault(); const values = new FormData(event.currentTarget); setBusy(true); setError(null);
      try { await unwrap(api.PUT('/api/system/administrator', { body: { username: String(values.get('username')), password: String(values.get('password')) } }));
        await queryClient.invalidateQueries({ queryKey: ['session'] }); close();
      } catch (failure) { setError(failure); } finally { setBusy(false); }
    }}><label>账号<input name="username" required maxLength={100} autoComplete="username" /></label><label>新密码<input name="password" type="password" required minLength={10} autoComplete="new-password" /></label><Button disabled={busy}>保存管理员设置</Button></form>
    <a className="muted inline-link" href="https://github.com/zeekmeta/Vernext" target="_blank" rel="noreferrer">Vernext 项目<ExternalLink size={14} /></a>
  </Dialog>;
}
