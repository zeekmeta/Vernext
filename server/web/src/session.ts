import { createContext, useContext } from 'react';

// 仅共享当前认证状态；页面数据和编辑内容仍由各页面拥有。
export const Authenticated = createContext(false);
export const useAuthenticated = () => useContext(Authenticated);
