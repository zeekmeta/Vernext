import { Fragment, useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useLocation, useNavigate, useParams } from 'react-router-dom';
import { ArrowLeft, ArrowRight, Box, X } from 'lucide-react';
import ReactMarkdown from 'react-markdown';
import { api, ApiError, appParams, releaseParams, unwrap, uploadArtifact, type ReleaseView } from '../api';
import { resolveChannel } from '../channels';
import { useAuthenticated } from '../session';
import { usePageLeaveGuard } from '../NavigationGuard';
import { date, size } from '../format';
import { Button } from '../components/ui/button';
import { Dialog } from '../components/ui/dialog';
import { CopyValue } from '../components/CopyValue';
import { ErrorNotice, Loading } from '../components/RequestState';
import { RidPicker, ridSelection, selectedRids, type RidSelection } from '../components/RidPicker';

type Draft = { base: ReleaseView; version: string; notes: string; rids: RidSelection };
const draftFrom = (base: ReleaseView): Draft => ({ base, version: base.version, notes: base.notes, rids: ridSelection(base.rids) });
const isDirty = (draft: Draft) => draft.version !== draft.base.version || draft.notes !== draft.base.notes ||
  selectedRids(draft.rids).length !== draft.base.rids.length || selectedRids(draft.rids).some(rid => !draft.base.rids.includes(rid));
const confirmationLabels = { delete: '删除草稿', force: '修改强制更新', publish: '确认发布', withdraw: '撤回发布' };

// 保存、上传、发布、撤回都以 Server 返回的 ReleaseView 为事实来源；按钮条件只提供交互反馈，
// 最终能否修改或发布仍由服务端复核，前端不复制签名和封存规则。
export function ReleasePage() {
  const { appId = '', releaseId = '' } = useParams();
  return <ReleaseEditor key={`${appId}/${releaseId}`} appId={appId} releaseId={releaseId} />;
}

function ReleaseEditor({ appId, releaseId }: { appId: string; releaseId: string }) {
  const navigate = useNavigate();
  const { search } = useLocation();
  const workspacePath = `/apps/${appId}${search}`;
  const queryClient = useQueryClient();
  const release = useQuery({ queryKey: ['release', appId, releaseId], queryFn: () => unwrap(api.GET('/api/apps/{appId}/releases/{releaseId}', { params: releaseParams(appId, releaseId) })) });
  const app = useQuery({ queryKey: ['app', appId], queryFn: () => unwrap(api.GET('/api/apps/{appId}', { params: appParams(appId) })) });
  const authenticated = useAuthenticated();
  const [draft, setDraft] = useState<Draft | null>(null);
  const [selectedChannel, setSelectedChannel] = useState('');
  const [unsaved, setUnsaved] = useState<Draft | null>(null);
  const [preview, setPreview] = useState(false);
  const [busy, setBusy] = useState('');
  const [error, setError] = useState<unknown>(null);
  const [progress, setProgress] = useState(0);
  const [controller, setController] = useState<AbortController | null>(null);
  const [confirm, setConfirm] = useState<{ action: keyof typeof confirmationLabels; release: ReleaseView; channel: string; isForced?: boolean } | null>(null);
  const needsImpact = confirm?.action === 'publish' || confirm?.action === 'force';
  const impact = useQuery({ queryKey: ['publication-impact', appId, releaseId, confirm?.release.revision],
    enabled: needsImpact,
    queryFn: () => unwrap(api.GET('/api/apps/{appId}/releases/{releaseId}/publication-impact', { params: releaseParams(appId, releaseId) })) });
  const operation = useRef<Promise<void> | null>(null);
  const returnAfterDelete = useRef(false);
  useLayoutEffect(() => () => { returnAfterDelete.current = false; }, []);
  const draftDirty = draft !== null && isDirty(draft);
  // 后台数据与编辑基准分离；有修改时连同原 revision 保留，不能用新 revision 保存旧字段。
  useEffect(() => {
    const latest = release.data;
    if (!latest || latest === draft?.base) return;
    if (draftDirty) {
      if (!latest.sealed) return;
      setUnsaved(draft);
    }
    setDraft(draftFrom(latest));
  }, [release.data, draft, draftDirty]);
  useEffect(() => () => { controller?.abort(); }, [controller]);
  useEffect(() => {
    if (!authenticated) { controller?.abort(); setConfirm(null); }
    else setError((current: unknown) => current instanceof ApiError && current.status === 401 ? null : current);
  }, [authenticated, controller]);
  const data = release.data;
  const editor = data?.sealed ? draftFrom(data) : draft;
  const version = editor?.version ?? '';
  const notes = editor?.notes ?? '';
  const rids = editor?.rids ?? ridSelection([]);
  const targets = selectedRids(rids);
  const dirty = !data?.sealed && draftDirty;
  const finish = useCallback(async () => {
    // 用户已确认去往其他页面或注销，删除只需完成缓存处理，由原导航继续。
    returnAfterDelete.current = false;
    controller?.abort();
    await operation.current;
  }, [controller]);
  // 远端封存后立即展示只读内容。原输入从 draft 转存到 unsaved 前后都要保护。
  const allowLeave = usePageLeaveGuard(draftDirty || unsaved !== null || !!busy, finish);
  if (release.isPending || app.isPending) return <Loading />;
  if (!data || !app.data) return <ErrorNotice error={release.error ?? app.error} retry={() => void release.refetch()} />;
  const channel = resolveChannel(app.data.channels.map(item => item.name), selectedChannel);
  const listKeys = [['releases', appId], ['app', appId], ['apps']];
  // 建稿时的后台查询可能已没有订阅者。先取消旧快照，避免迟到的响应把失效缓存重新标为最新。
  const cancelListReads = () => Promise.all(listKeys.map(queryKey => queryClient.cancelQueries({ queryKey })));
  const invalidateLists = () => Promise.all(listKeys.map(queryKey => queryClient.invalidateQueries({ queryKey })));
  const refresh = async (changed: ReleaseView) => {
    // 一个版本变化会影响版本列表和渠道当前版本；同时失效相关查询，避免返回列表仍看到旧状态。
    setDraft(draftFrom(changed));
    queryClient.setQueryData(['release', appId, releaseId], changed);
    await cancelListReads();
    await invalidateLists();
  };
  const runOperation = (stage: string, action: () => Promise<void>) => {
    if (!authenticated || operation.current) return Promise.resolve();
    setBusy(stage); setError(null);
    operation.current = action().catch(setError).finally(() => { setBusy(''); operation.current = null; });
    return operation.current;
  };
  const perform = (stage: string, action: () => Promise<ReleaseView>) => runOperation(stage, async () => {
    try { await refresh(await action()); }
    catch (failure) {
      setError(failure);
      // 响应未知时读取实际发布记录；错误仍可见，不重放修改。
      if (!dirty) {
        try { await refresh(await unwrap(api.GET('/api/apps/{appId}/releases/{releaseId}', { params: releaseParams(appId, releaseId) }))); } catch { /* 保留最后已确认快照。 */ }
      } else if (failure instanceof ApiError && failure.status === 409) {
        await release.refetch();
      }
      if (failure instanceof ApiError && failure.status === 401) void queryClient.invalidateQueries({ queryKey: ['session'] });
    }
  });
  const reload = async () => {
    const changed = await release.refetch();
    if (changed.data && !changed.isError) {
      if (!changed.data.sealed) setDraft(draftFrom(changed.data));
      setError(null);
    }
  };
  return <>
    <button className="back-link" onClick={() => navigate(workspacePath)}><ArrowLeft size={15} />{app.data.name}</button>
    <div className="page-heading release-heading"><div><p className="eyebrow">版本详情</p><h1 className="mono">{data.version}<span className={'badge ' + (data.sealed && data.publications.some(p => p.active) ? 'success' : '')}>{data.sealed ? data.publications.some(p => p.active) ? '已发布' : '已撤回' : '草稿'}</span></h1><p className="muted">创建于 {date(data.createdAt)}</p></div>
      <div className="actions">{!data.sealed && <Button variant="outline" disabled={!!busy} onClick={() => setConfirm({ action: 'delete', release: data, channel })}>删除草稿</Button>}
        <Button disabled={!!busy || dirty || !data.rids.length || !channel || data.rids.some(rid => !data.artifacts.some(a => a.rid === rid))} onClick={() => setConfirm({ action: 'publish', release: data, channel, isForced: data.publications.find(p => p.channel === channel && p.active)?.isForced ?? false })}>发布到 {channel}<ArrowRight size={16} /></Button></div></div>
    {dirty && draft?.base.revision !== data.revision && <p className="notice" role="status">服务端版本已改变，当前输入仍保留；保存时将校验原编辑版本。</p>}
    {unsaved && <section className="notice" aria-label="封存前的未保存修改">
      <p role="status">此版本已被封存。下方展示服务端内容，未保存的输入可以在此复制。</p>
      <details><summary>查看未保存的输入</summary><p>{unsaved.version} · {selectedRids(unsaved.rids).join('、')}</p>
        <pre className="breakable">{unsaved.notes}</pre></details>
      <div className="actions"><CopyValue label="复制未保存的输入" text={`${unsaved.version}\n${selectedRids(unsaved.rids).join('、')}\n\n${unsaved.notes}`} />
        <Button type="button" variant="ghost" onClick={() => setUnsaved(null)}>放弃本地输入</Button></div>
    </section>}
    <ErrorNotice error={error} retry={() => void reload()} />
    <div className="editor-grid"><div><section className="surface"><div className="section-heading"><h2>版本信息</h2>{!data.sealed && <span className="muted">{dirty ? '有未保存修改' : '已保存'}</span>}</div>
      <form onSubmit={event => {
        event.preventDefault();
        if (!targets.length || busy || data.sealed) return;
        void perform('保存', () => unwrap(api.PATCH('/api/apps/{appId}/releases/{releaseId}', {
          params: releaseParams(appId, releaseId), body: { revision: draft!.base.revision, version, notes, rids: targets } })));
      }}><label>版本号<input value={version} readOnly={data.sealed} disabled={!!busy} onChange={e => setDraft(current => current && ({ ...current, version: e.target.value }))} required maxLength={128} /></label>
        <RidPicker value={rids} onChange={value => setDraft(current => current && ({ ...current, rids: value }))} disabled={data.sealed || !!busy} />
        <div className="section-heading">{preview || data.sealed ? <span className="field-title">更新说明</span> : <label className="field-title" htmlFor="release-notes">更新说明</label>}
          {!data.sealed && <Button type="button" variant="ghost" onClick={() => setPreview(!preview)}>{preview ? '编辑' : '预览'}</Button>}</div>
        {preview || data.sealed ? <div className="markdown"><ReactMarkdown>{notes || '暂无更新说明。'}</ReactMarkdown></div>
          : <textarea id="release-notes" rows={10} value={notes} disabled={!!busy} onChange={e => setDraft(current => current && ({ ...current, notes: e.target.value }))} placeholder="本次版本更新了什么？支持 Markdown。" />}
        {!data.sealed && <div className="actions"><Button variant="outline" type="submit" disabled={!!busy || !dirty || !targets.length}>{busy === '保存' ? '正在保存…' : '保存草稿'}</Button></div>}
      </form></section>
      <section className="surface"><div className="section-heading"><div><h2>平台归档</h2><p className="muted">每个平台一个完整 ZIP 或 tar.gz，全部上传后发布。</p></div></div>
        {data.rids.map(rid => {
          const artifact = data.artifacts.find(item => item.rid === rid);
          return <div className="artifact-row" key={rid}><div className="artifact-icon"><Box size={20} /></div><div className="artifact-info"><code>{rid}</code>
            <p>{artifact ? artifact.fileName : '等待上传归档'}</p>{artifact && <small className="muted">{size(artifact.size)} · SHA-256 <span className="mono">{artifact.sha256.slice(0, 12)}…</span></small>}</div>
            <span className={'badge ' + (artifact ? 'success' : '')}>{artifact ? '已上传' : '未上传'}</span>
            {!data.sealed && <label className={'button outline file-button ' + (busy || dirty ? 'disabled' : '')}>{artifact ? '替换归档' : '上传归档'}<input type="file" accept=".zip,.tar.gz" disabled={!!busy || dirty} onChange={event => {
              const file = event.target.files?.[0]; event.target.value = '';
              if (!file) return;
              // 一次上传一个 RID，成功响应更新 revision 后再允许下一次，避免同草稿并发写入冲突。
              const abort = new AbortController(); setController(abort); setProgress(0);
              void perform('上传 ' + rid, () => uploadArtifact(appId, data, rid, file, abort.signal, setProgress)).finally(() => setController(null));
            }} /></label>}</div>;
        })}
        {controller && <div className="upload-progress" role="status"><div><span>{busy} · {progress >= 100 ? '服务正在校验与保存…' : Math.round(progress) + '%'}</span><Button variant="ghost" onClick={() => controller.abort()}><X size={15} />取消上传</Button></div><progress max={100} value={progress} /></div>}
        {dirty && <p className="muted">先保存版本信息，再上传归档或发布。</p>}
      </section></div>
      <aside><section className="surface publication-panel"><h2>渠道发布</h2><p className="muted">发布后不能修改版本内容，可将同一版本发布到其他渠道。</p>
        <label>目标渠道<select value={channel} onChange={e => setSelectedChannel(e.target.value)}>{app.data.channels.map(item => <option key={item.name}>{item.name}</option>)}</select></label>
        <div className="publication-list">{app.data.channels.map(item => {
          const publication = data.publications.find(value => value.channel === item.name);
          return <div key={item.name}><div><strong>{item.name}</strong><span className={'badge ' + (publication?.active ? 'success' : '')}>{publication ? publication.active ? (publication.isForced ? '强制更新' : '普通更新') : '已撤回' : '尚未发布'}</span></div>
            {publication && <small className="muted">{date(publication.publishedAt)}</small>}
            {publication?.active && <><Button variant="ghost" disabled={!!busy || dirty} onClick={() => setConfirm({ action: 'force', release: data, channel: item.name, isForced: !publication.isForced })}>修改强制更新</Button>
              <Button variant="ghost" disabled={!!busy} onClick={() => setConfirm({ action: 'withdraw', release: data, channel: item.name })}>撤回发布</Button></>}
          </div>;
        })}</div><p className="muted">撤回停止本条发布的发现和强制要求，客户端不会自动降级。</p></section></aside></div>
    <Dialog open={confirm !== null && authenticated} onOpenChange={open => { if (!open) setConfirm(null); }}
      title={confirm ? confirmationLabels[confirm.action] : ''}
      description={confirm?.action === 'delete' ? '此草稿将从版本列表移除。' : confirm?.action === 'withdraw'
        ? '撤回后，客户端将无法在该渠道发现此发布，其强制更新要求也将停止生效。'
        : '确认本次渠道与强制选择，其他有效强制发布仍然生效。'}>
      <dl className="confirmation"><dt>应用</dt><dd>{app.data.name}</dd><dt>版本</dt><dd className="mono">{confirm?.release.version}</dd>{confirm?.action !== 'delete' && <><dt>渠道</dt><dd>{confirm?.channel}</dd><dt>平台</dt><dd>{confirm?.release.rids.join('、')}</dd></>}</dl>
      {confirm?.action === 'publish' && <dl className="confirmation">{confirm.release.artifacts.map(artifact =>
        <Fragment key={artifact.rid}><dt className="breakable">{artifact.rid} · SHA-256</dt><dd className="mono breakable">{artifact.sha256}</dd></Fragment>)}</dl>}
      {confirm && needsImpact && <><label><input type="checkbox" checked={confirm.isForced ?? false} onChange={e => setConfirm({ ...confirm, isForced: e.target.checked })} /> 强制更新</label><p className="muted">要求该渠道低于此版本的用户升级。普通新版不会取消其他发布的强制要求。</p>
        <ErrorNotice error={impact.error} retry={() => void impact.refetch()} />
        {impact.isPending ? <Loading /> : impact.data?.filter(item => item.channel === confirm.channel).map(item => <p key={item.rid}>{item.rid}：{item.currentMinimumVersion ?? '无强制要求'} → {(confirm.isForced ? item.forcedMinimumVersion : item.optionalMinimumVersion) ?? '无强制要求'}</p>)}
        <small className="muted">影响以服务端提交结果为准。</small></>}
      <div className="actions"><Button variant="outline" onClick={() => setConfirm(null)}>取消</Button><Button variant={confirm?.action === 'delete' || confirm?.action === 'withdraw' ? 'destructive' : 'default'} disabled={!!busy || (needsImpact && (impact.isPending || impact.isError || !impact.data))} onClick={async () => {
        const action = confirm; if (!action || !authenticated) return; setConfirm(null);
        if (action.action === 'delete') {
          await runOperation('删除', async () => {
            returnAfterDelete.current = true;
            await unwrap(api.DELETE('/api/apps/{appId}/releases/{releaseId}', { params: { path: { appId, releaseId }, query: { revision: action.release.revision } } }));
            await cancelListReads();
            void invalidateLists();
            if (returnAfterDelete.current) {
              allowLeave();
              navigate(workspacePath, { replace: true });
            }
          });
          return;
        }
        const params = { path: { appId, releaseId, channel: action.channel } };
        const body = { revision: action.release.revision, isForced: action.isForced ?? false };
        if (action.action === 'withdraw') await perform('撤回', () => unwrap(api.DELETE(
          '/api/apps/{appId}/releases/{releaseId}/publications/{channel}', { params: { ...params, query: { revision: body.revision } } })));
        else if (action.action === 'force') await perform('修改强制更新', () => unwrap(api.PUT(
          '/api/apps/{appId}/releases/{releaseId}/publications/{channel}/forced', { params, body })));
        else await perform('发布', () => unwrap(api.PUT('/api/apps/{appId}/releases/{releaseId}/publications/{channel}', {
          params, body: { ...body, expectedArtifacts: action.release.artifacts.map(({ rid, sha256 }) => ({ rid, sha256 })) },
        })));
      }}>{confirm?.action === 'force' ? '确认修改' : confirm?.action === 'withdraw' ? '确认撤回' : confirm ? confirmationLabels[confirm.action] : ''}</Button></div>
    </Dialog>
  </>;
}
