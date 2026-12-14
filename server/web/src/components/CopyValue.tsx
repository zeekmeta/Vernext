import { useState } from 'react';
import { Copy } from 'lucide-react';
import { Button } from './ui/button';
import { ErrorNotice } from './RequestState';

// 复制操作和反馈复用于接入代码、公钥与一次性发布令牌。
export function CopyValue({ text, label = '复制' }: { text: string; label?: string }) {
  const [copied, setCopied] = useState(false);
  const [error, setError] = useState<unknown>(null);
  return <div className="copy-control"><Button type="button" variant="outline" onClick={async () => {
    setError(null);
    try {
      if (!navigator.clipboard) throw new Error('浏览器未提供剪贴板，请选中内容手动复制。');
      await navigator.clipboard.writeText(text);
      setCopied(true);
      setTimeout(() => setCopied(false), 1800);
    } catch (failure) { setError(failure); }
  }}>
    <Copy size={15} />{copied ? '已复制' : label}</Button><ErrorNotice error={error} /></div>;
}
