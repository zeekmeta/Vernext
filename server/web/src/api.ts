import createClient from 'openapi-fetch';
import type { paths, components } from './generated/api';

// 复用 OpenAPI 生成的契约；这里仅补齐浏览器会话、错误提取和上传进度，不手写另一套 DTO。
export type AppView = components['schemas']['AppView'];
export type ReleaseView = components['schemas']['ReleaseView'];
export type IntegrationView = components['schemas']['IntegrationView'];

// 多个页面共用的类型化路径参数；业务请求仍直接使用生成的 API 契约。
export const appParams = (appId: string) => ({ path: { appId } });
export const releaseParams = (appId: string, releaseId: string) => ({ path: { appId, releaseId } });

let csrfToken = '';
// 以页面 baseURI 推导 API 根路径，不用当前 SPA 路由拼接地址；请求保持同源，浏览器携带会话 Cookie。
export const api = createClient<paths>({ baseUrl: new URL('./', document.baseURI).pathname });
api.use({
  onRequest({ request }) {
    if (request.method !== 'GET' && request.method !== 'HEAD') request.headers.set('X-CSRF-TOKEN', csrfToken);
    return request;
  },
});
export function setCsrf(value: string) { csrfToken = value; }
// 保留服务端错误身份，交互可区分编辑冲突与认证失效，不解析中文提示判断状态。
export class ApiError extends Error {
  readonly status: number;
  readonly code: string | undefined;
  constructor(status: number, problem?: { detail?: string; code?: string }) {
    super(problem?.detail ?? `请求失败（${status}）`);
    this.status = status;
    this.code = problem?.code;
  }
}
export async function unwrap<T>(promise: Promise<{ data?: T; error?: unknown; response: Response }>): Promise<T> {
  const result = await promise;
  if (!result.response.ok) {
    throw new ApiError(result.response.status, result.error as { detail?: string; code?: string });
  }
  return result.data as T;
}

/**
 * 使用 XHR 取得浏览器原生上传进度，认证方式与普通 API 一致。
 * 每个 RID 单独上传并携带草稿 revision；成功以服务返回的新草稿为准，100% 只代表传输完成。
 * 中断或响应丢失时服务可能已经提交，调用方应重新读取状态后决定下一步。
 */
export function uploadArtifact(appId: string, release: ReleaseView, rid: string, file: File, signal: AbortSignal, progress: (value: number) => void): Promise<ReleaseView> {
  return new Promise((resolve, reject) => {
    const root = new URL('./', document.baseURI);
    const url = new URL(`api/apps/${encodeURIComponent(appId)}/releases/${release.id}/artifacts/${encodeURIComponent(rid)}`, root);
    url.search = new URLSearchParams({ revision: String(release.revision), fileName: file.name, format: file.name.endsWith('.tar.gz') ? 'tar.gz' : 'zip' }).toString();
    const request = new XMLHttpRequest();
    request.open('PUT', url);
    request.setRequestHeader('Content-Type', 'application/octet-stream');
    request.setRequestHeader('X-CSRF-TOKEN', csrfToken);
    request.upload.onprogress = event => { if (event.lengthComputable) progress(event.loaded / event.total * 100); };
    const abort = () => request.abort();
    signal.addEventListener('abort', abort);
    request.onloadend = () => signal.removeEventListener('abort', abort);
    request.onload = () => {
      let data: unknown;
      try { data = JSON.parse(request.responseText); } catch { reject(new Error('上传响应不完整，请重新读取版本确认状态。')); return; }
      if (request.status >= 200 && request.status < 300) resolve(data as ReleaseView);
      else reject(new ApiError(request.status, data as { detail?: string; code?: string }));
    };
    request.onerror = () => reject(new Error('上传连接中断，请检查网络并重新读取版本。'));
    request.onabort = () => reject(new DOMException('上传已取消', 'AbortError'));
    if (signal.aborted) { reject(new DOMException('上传已取消', 'AbortError')); return; }
    request.send(file);
  });
}
