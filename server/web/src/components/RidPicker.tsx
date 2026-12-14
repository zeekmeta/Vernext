import { splitList } from '../format';

const ridOptions = [
  { value: 'win-x64', label: 'Windows · x64' },
  { value: 'linux-x64', label: 'Linux · x64' },
  { value: 'osx-arm64', label: 'macOS · Apple 芯片' },
  { value: 'osx-x64', label: 'macOS · Intel' },
] as const;
const knownRids = new Set<string>(ridOptions.map(option => option.value));
// 常用 RID 用勾选降低输入成本，未知 RID 保留为文本；此列表是界面预设，不是 SDK 支持平台的声明。
export type RidSelection = { presets: string[]; custom: string };
export const ridSelection = (rids: string[]): RidSelection => ({
  presets: rids.filter(rid => knownRids.has(rid)), custom: rids.filter(rid => !knownRids.has(rid)).join(' '),
});
export const selectedRids = (value: RidSelection) => [...new Set([...value.presets, ...splitList(value.custom)])];

export function RidPicker({ value, onChange, disabled = false }: { value: RidSelection; onChange: (value: RidSelection) => void; disabled?: boolean }) {
  const selected = selectedRids(value);
  const toggle = (rid: string) => onChange(ridSelection(selected.includes(rid) ? selected.filter(value => value !== rid) : [...selected, rid]));
  return <fieldset className="rid-picker" disabled={disabled}>
    <legend>目标平台</legend>
    <div className="rid-options">
      {ridOptions.map(option => <label className={'rid-option' + (selected.includes(option.value) ? ' selected' : '')} key={option.value}>
        <input type="checkbox" checked={selected.includes(option.value)} onChange={() => toggle(option.value)} />
        <span><strong>{option.label}</strong><code>{option.value}</code></span>
      </label>)}
    </div>
    <label className="rid-custom">其他 RID（可选）<input value={value.custom} onChange={event => onChange({ ...value, custom: event.target.value })} placeholder="例如 linux-arm64" /><small>多个 RID 用空格或逗号分隔。</small></label>
    <small>{selected.length ? '每个已选平台需上传一个完整归档。' : '请至少选择一个平台，或填写其他 RID。'}</small>
  </fieldset>;
}
