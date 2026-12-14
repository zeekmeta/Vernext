import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { Check, ChevronDown, Monitor, Moon, Sun } from 'lucide-react';

type Preference = 'light' | 'dark' | 'system';
const parse = (value: string | null): Preference => value === 'light' || value === 'dark' ? value : 'system';
function read(): Preference { try { return parse(localStorage.getItem('vernext.theme')); } catch { return 'system'; } }
const ThemeContext = createContext<{ preference: Preference; change: (value: Preference) => void }>({ preference: 'system', change: () => {} });

export function ThemeProvider({ children }: { children: ReactNode }) {
  // 保存的是用户偏好，system 仍随系统变化；不把某次解析出的深浅色写回偏好。
  const [preference, setPreference] = useState<Preference>(read);
  useEffect(() => {
    const query = matchMedia('(prefers-color-scheme: dark)');
    const apply = () => {
      const dark = preference === 'dark' || preference === 'system' && query.matches;
      document.documentElement.classList.toggle('dark', dark);
      document.documentElement.style.colorScheme = dark ? 'dark' : 'light';
    };
    apply();
    query.addEventListener('change', apply);
    // storage 同步同源其他标签页的选择；组件卸载或偏好切换时释放旧监听，避免重复应用。
    const sync = (event: StorageEvent) => { if (event.key === 'vernext.theme' || event.key === null) setPreference(parse(event.newValue)); };
    window.addEventListener('storage', sync);
    return () => { query.removeEventListener('change', apply); window.removeEventListener('storage', sync); };
  }, [preference]);
  const change = (value: Preference) => { setPreference(value); try { localStorage.setItem('vernext.theme', value); } catch {} };
  return <ThemeContext.Provider value={{ preference, change }}>{children}</ThemeContext.Provider>;
}

export function ThemeMenu() {
  const { preference, change } = useContext(ThemeContext);
  const [open, setOpen] = useState(false);
  const root = useRef<HTMLDivElement>(null);
  const options: { value: Preference; label: string; Icon: typeof Monitor }[] = [
    { value: 'system', label: '跟随系统', Icon: Monitor },
    { value: 'light', label: '浅色', Icon: Sun },
    { value: 'dark', label: '深色', Icon: Moon },
  ];
  const current = options.find(option => option.value === preference) ?? options[0];

  useEffect(() => {
    if (!open) return;
    const closeOnOutside = (event: PointerEvent) => {
      if (!root.current?.contains(event.target as Node)) setOpen(false);
    };
    const closeOnEscape = (event: KeyboardEvent) => { if (event.key === 'Escape') setOpen(false); };
    document.addEventListener('pointerdown', closeOnOutside);
    document.addEventListener('keydown', closeOnEscape);
    return () => {
      document.removeEventListener('pointerdown', closeOnOutside);
      document.removeEventListener('keydown', closeOnEscape);
    };
  }, [open]);

  return <div className={'theme-menu' + (open ? ' open' : '')} ref={root}>
    <button type="button" className="theme-trigger" aria-haspopup="menu" aria-expanded={open}
      aria-label={`主题：${current.label}`} onClick={() => setOpen(value => !value)}>
      <current.Icon size={16} aria-hidden /><span>{current.label}</span><ChevronDown size={14} aria-hidden />
    </button>
    {open && <div className="theme-popover" role="menu" aria-label="主题模式">
      {options.map(option => <button key={option.value} type="button" role="menuitemradio" aria-checked={preference === option.value}
        className="theme-option" onClick={() => { change(option.value); setOpen(false); }}>
        <option.Icon size={16} aria-hidden /><span>{option.label}</span>{preference === option.value && <Check size={15} aria-hidden />}
      </button>)}
    </div>}
  </div>;
}
