import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createBrowserRouter, RouterProvider } from 'react-router-dom';
import { ThemeProvider } from './theme';
import { App } from './App';
import { AppsPage } from './pages/AppsPage';
import { AppWorkspacePage } from './pages/AppWorkspacePage';
import { ReleasePage } from './pages/ReleasePage';
import { Navigate } from 'react-router-dom';
import './styles.css';

const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 15_000 }, mutations: { retry: false } } });
const basename = new URL(document.baseURI).pathname.replace(/\/$/, '');
const router = createBrowserRouter([{ element: <App />, children: [
  { path: '/apps', element: <AppsPage /> },
  { path: '/apps/:appId', element: <AppWorkspacePage /> },
  { path: '/apps/:appId/releases/:releaseId', element: <ReleasePage /> },
  { path: '*', element: <Navigate to="/apps" replace /> },
] }], { basename });
createRoot(document.getElementById('root')!).render(
  <StrictMode><QueryClientProvider client={queryClient}><ThemeProvider><RouterProvider router={router} /></ThemeProvider></QueryClientProvider></StrictMode>,
);
