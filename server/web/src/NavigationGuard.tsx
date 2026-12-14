import { createContext, useCallback, useContext, useEffect, useRef, type ReactNode } from 'react';
import { useBlocker } from 'react-router-dom';

type LeaveCheck = () => Promise<boolean>;
const GuardContext = createContext<{ register: (check: LeaveCheck) => () => void; leave: LeaveCheck }>({
  register: () => () => {}, leave: async () => true,
});

// 一个活动页面注册一份离开检查，路由和主动注销共用；草稿仍由页面自身持有。
export function NavigationGuard({ children }: { children: ReactNode }) {
  const current = useRef<LeaveCheck | null>(null);
  const register = useCallback((check: LeaveCheck) => {
    current.current = check;
    return () => { if (current.current === check) current.current = null; };
  }, []);
  const leave = useCallback(async () => await current.current?.() ?? true, []);
  return <GuardContext.Provider value={{ register, leave }}>{children}</GuardContext.Provider>;
}

export const useLeavePage = () => useContext(GuardContext).leave;

export function usePageLeaveGuard(pending: boolean, finish: () => Promise<void>) {
  const { register } = useContext(GuardContext);
  const completed = useRef(false);
  const check = useCallback(async () => {
    if (!pending || completed.current) return true;
    if (!window.confirm('当前有未保存修改或正在执行操作，确定离开？')) return false;
    await finish();
    return true;
  }, [pending, finish]);
  useEffect(() => register(check), [register, check]);
  const blocker = useBlocker(() => pending && !completed.current);
  const checking = useRef(false);
  useEffect(() => {
    if (blocker.state !== 'blocked') { checking.current = false; return; }
    if (checking.current) return;
    checking.current = true;
    // 请求收尾会重绘页面；直到路由离开 blocked 状态前不再放行同一导航。
    void check().then(leave => { if (leave) blocker.proceed(); else blocker.reset(); });
  }, [blocker, check]);
  useEffect(() => {
    if (!pending) return;
    const prevent = (event: BeforeUnloadEvent) => { if (!completed.current) event.preventDefault(); };
    window.addEventListener('beforeunload', prevent);
    return () => window.removeEventListener('beforeunload', prevent);
  }, [pending]);
  // 已明确确认并成功删除的页面不再重复询问离开；调用只影响本次挂载。
  return () => { completed.current = true; };
}
