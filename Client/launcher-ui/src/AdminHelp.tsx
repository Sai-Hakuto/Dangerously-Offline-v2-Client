import { useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import type { AdminSetting } from "./App";
import { tr } from "./i18n";
import { chosenValue, displayValue, readOnlyHint, settingContext, settingExample, settingOptions, settingSummary, type Drafts } from "./adminSettings";

interface Spot { anchor: HTMLButtonElement; name: string; pinned: boolean }

export function useAdminHelp() {
  const [spot, setSpot] = useState<Spot | null>(null);
  const timer = useRef<number | null>(null);
  const stay = () => { if (timer.current !== null) window.clearTimeout(timer.current); };
  const dismiss = () => { stay(); setSpot(null); };
  const leave = () => {
    stay();
    timer.current = window.setTimeout(() => setSpot(s => s?.pinned ? s : null), 180);
  };
  useLayoutEffect(() => () => stay(), []);

  const button = (s: AdminSetting) => {
    const open = spot?.name === s.name;
    const show = (anchor: HTMLButtonElement, pin: boolean) => {
      stay();
      setSpot(other => {
        if (other?.anchor === anchor && other.pinned) return pin ? null : other;
        return { anchor, name: s.name, pinned: pin };
      });
    };
    return <button type="button" className="admin-help-button" aria-label={tr("Подробнее о настройке «{0}»", s.title)}
      aria-expanded={open} aria-describedby={open ? "admin-help-popup" : undefined}
      onMouseEnter={e => show(e.currentTarget, false)} onMouseLeave={leave}
      onFocus={e => { if (e.target.matches(":focus-visible")) show(e.currentTarget, false); }}
      onBlur={() => { if (open) dismiss(); }} onClick={e => show(e.currentTarget, true)}>?</button>;
  };
  const render = (settings: Map<string, AdminSetting>, drafts: Drafts) => {
    const s = spot && settings.get(spot.name);
    return spot && s ? <Popover anchor={spot.anchor} setting={s} settings={settings}
      drafts={drafts} dismiss={dismiss} stay={stay} leave={leave} /> : null;
  };
  return { button, render };
}

function Popover({ anchor, setting: s, settings, drafts, dismiss, stay, leave }: {
  anchor: HTMLButtonElement; setting: AdminSetting; settings: Map<string, AdminSetting>;
  drafts: Drafts; dismiss: () => void; stay: () => void; leave: () => void;
}) {
  const panel = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const node = panel.current!;
    const position = () => {
      const rect = anchor.getBoundingClientRect();
      const gap = 10;
      const right = rect.right + gap;
      const left = rect.left - node.offsetWidth - gap;
      const x = right + node.offsetWidth <= innerWidth - gap ? right : left >= gap ? left : innerWidth - node.offsetWidth - gap;
      node.style.left = Math.max(gap, x) + "px";
      node.style.top = Math.max(gap, Math.min(rect.top - 20, innerHeight - node.offsetHeight - gap)) + "px";
    };
    position();
    const outside = (e: Event) => {
      if (e.target !== anchor && !node.contains(e.target as Node)) dismiss();
    };
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); dismiss(); }
      if (e.target === anchor && (e.key === "ArrowDown" || e.key === "ArrowUp")) {
        e.preventDefault();
        node.scrollBy(0, e.key === "ArrowDown" ? 50 : -50);
      }
    };
    window.addEventListener("resize", position);
    document.addEventListener("scroll", outside, true);
    document.addEventListener("pointerdown", outside, true);
    document.addEventListener("keydown", key, true);
    return () => {
      window.removeEventListener("resize", position);
      document.removeEventListener("scroll", outside, true);
      document.removeEventListener("pointerdown", outside, true);
      document.removeEventListener("keydown", key, true);
    };
  });
  useLayoutEffect(() => { panel.current!.scrollTop = 0; }, [s.name]);
  const options = settingOptions(s, tr);
  const note = settingContext(s, tr);
  const selected = chosenValue(s, drafts) ?? s.default;
  const value = (raw: string | null) => displayValue(s, raw, tr);
  return createPortal(
    <div id="admin-help-popup" role="tooltip" className="admin-help-popup" ref={panel}
      onMouseEnter={stay} onMouseLeave={leave}>
      <h3>{s.title}</h3>
      <p>{settingSummary(s, tr)}</p>
      {options.length > 0 && <dl className="admin-effects">{options.map(({ literal, effect }) =>
        <div key={literal} className={literal.split(" / ").some(code => selected?.split(",").some(v => v.trim() === code)) ? "selected" : ""}>
          <dt>{literal}</dt><dd>{effect}</dd>
        </div>)}</dl>}
      {note && <p>{note}</p>}
      {s.kind === "number" && s.min !== undefined && s.max !== undefined &&
        <p>{tr("Целое число от {0} до {1}", s.min, s.max)}</p>}
      <dl className="admin-facts">
        {s.editable && settingExample.has(s.name) && <div><dt>{tr("Пример ввода")}</dt><dd className="mono">{settingExample.get(s.name)}</dd></div>}
        <div><dt>{tr("Сейчас")}</dt><dd>{value(s.value)}</dd></div>
        {s.pending && <div><dt>{tr("После применения")}</dt><dd>{value(s.pending.value)}</dd></div>}
        {drafts[s.name] !== undefined && <div><dt>{tr("Черновик")}</dt><dd>{value(drafts[s.name])}</dd></div>}
        {s.editable && !s.required && <div><dt>{tr("Если сбросить")}</dt><dd>{value(null)}</dd></div>}
        {s.needs?.map(need => {
          const dep = settings.get(need.setting);
          return <div key={need.setting}><dt>{need.enforced ? tr("Требуется") : tr("Связано с")}</dt>
            <dd>{dep ? dep.title + " · " + displayValue(dep, chosenValue(dep, drafts), tr) : need.setting}</dd></div>;
        })}
      </dl>
      {s.required && <p>{tr("Обязательный параметр сервера")}</p>}
      <p className="admin-help-note">{s.editable ? (s.restartRequired ? tr("Применяется при перезапуске сервера.") : tr("Перезапуск не требуется.")) : readOnlyHint(s, tr)}</p>
    </div>, document.body);
}
