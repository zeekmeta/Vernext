import { RefreshCw } from 'lucide-react';
import { Button } from './ui/button';

// 请求失败保留原始错误说明；加载状态通过同一处无障碍提示呈现。
const message = (error: unknown) => error instanceof Error ? error.message : '操作未完成，请重试。';

export function ErrorNotice({ error, retry }: { error: unknown; retry?: () => void }) {
  return error ? <div className="notice error" role="alert"><span>{message(error)}</span>{retry && <Button type="button" variant="ghost" onClick={retry}><RefreshCw size={15} />重新读取</Button>}</div> : null;
}
export function Loading() { return <div className="loading" role="status">正在读取…</div>; }
