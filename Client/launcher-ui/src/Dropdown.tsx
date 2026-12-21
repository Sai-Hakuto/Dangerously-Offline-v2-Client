import { useId, useLayoutEffect, useRef, useState, type KeyboardEvent } from "react";
import { createPortal } from "react-dom";
import "./dropdown.css";

type DropdownProps<T extends string | number> = {
  id?: string;
  label: string;
  title?: string;
  className?: string;
  disabled?: boolean;
  options: readonly { value: T; label: string }[];
  value: T;
  onChange: (value: T) => void;
};

/** Place the menu in the viewport, outside scrolling sheets, keeping the trigger visible. */
function positionMenu(anchor: HTMLElement, menu: HTMLElement) {
  const rect = anchor.getBoundingClientRect();
  const edge = 8, gap = 5;
  const width = innerWidth - 2 * edge;
  menu.style.minWidth = Math.min(width, Math.max(rect.width, 160)) + "px";
  menu.style.maxWidth = Math.min(width, Math.max(rect.width, 440)) + "px";
  const below = innerHeight - rect.bottom - edge - gap;
  const above = rect.top - edge - gap;
  const maxHeight = 284; // Eight standard options and the menu's padding and border.
  const flip = below < Math.min(menu.scrollHeight + 2, maxHeight) && above > below;
  menu.style.maxHeight = Math.min(maxHeight, flip ? above : below) + "px";
  menu.style.top = (flip ? rect.top - menu.offsetHeight - gap : rect.bottom + gap) + "px";
  menu.style.left = Math.max(edge, Math.min(rect.left, innerWidth - menu.offsetWidth - edge)) + "px";
}

/** Select-only combobox. Focus stays on the trigger, and browsing choices never writes settings. */
export function Dropdown<T extends string | number>({
  id, label, title, className = "", disabled = false, value, options, onChange,
}: DropdownProps<T>) {
  const listId = useId();
  const anchor = useRef<HTMLButtonElement>(null);
  const menu = useRef<HTMLDivElement>(null);
  const search = useRef({ text: "", time: 0 });
  const [cursor, setCursor] = useState<number | null>(null);
  const current = options.findIndex(o => o.value === value);
  const locked = disabled || !options.length;
  const open = cursor !== null && !locked;
  const active = Math.max(0, Math.min(cursor ?? current, options.length - 1));
  const close = () => { setCursor(null); search.current.text = ""; };
  const choose = (index: number) => {
    close();
    if (!locked && options[index] && index !== current) onChange(options[index].value);
  };

  useLayoutEffect(() => {
    if (locked) close();
    if (!open) return;
    const button = anchor.current!, list = menu.current!;
    const position = () => positionMenu(button, list);
    const outside = (event: Event) => {
      const target = event.target as Node;
      if (!button.contains(target) && !list.contains(target)) close();
    };
    const onScroll = (event: Event) => {
      if (!list.contains(event.target as Node)) position();
    };
    position();
    const observer = new ResizeObserver(position);
    observer.observe(button);
    observer.observe(list);
    // An admin draft can grow a row and scroll its container while the menu opens.
    const visibility = new IntersectionObserver(([entry]) => { if (!entry.isIntersecting) close(); });
    visibility.observe(button);
    window.addEventListener("resize", position);
    window.addEventListener("blur", close);
    document.addEventListener("pointerdown", outside, true);
    document.addEventListener("scroll", onScroll, true);
    document.addEventListener("animationend", position);
    return () => {
      observer.disconnect();
      visibility.disconnect();
      window.removeEventListener("resize", position);
      window.removeEventListener("blur", close);
      document.removeEventListener("pointerdown", outside, true);
      document.removeEventListener("scroll", onScroll, true);
      document.removeEventListener("animationend", position);
    };
  }, [open, locked]);

  useLayoutEffect(() => {
    if (open) menu.current?.children[active]?.scrollIntoView({ block: "nearest" });
  }, [open, active]);

  const onKeyDown = (e: KeyboardEvent<HTMLButtonElement>) => {
    if (locked || e.ctrlKey || e.metaKey || e.nativeEvent.isComposing) return;
    if (e.key === "Tab") { close(); return; }
    if (e.key === "Escape" && !open) return;
    if (e.key.length > 1) search.current.text = "";
    if (e.key === "Escape" || (e.altKey && e.key === "ArrowUp")) close();
    else if (e.key === "Enter" || e.key === " ") {
      if (!e.repeat) { if (open) choose(active); else setCursor(active); }
    } else if (e.key === "Home") setCursor(0);
    else if (e.key === "End") setCursor(options.length - 1);
    else if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      const step = e.altKey ? 0 : e.key === "ArrowDown" ? 1 : -1;
      setCursor(Math.max(0, Math.min((cursor ?? current) + step, options.length - 1)));
    } else if (open && (e.key === "PageDown" || e.key === "PageUp")) {
      const list = menu.current!;
      const count = Math.max(1, Math.floor(list.clientHeight / list.children[active].clientHeight));
      const step = e.key === "PageDown" ? count : -count;
      setCursor(Math.max(0, Math.min(active + step, options.length - 1)));
    } else if (e.key.length === 1 && !e.altKey) {
      const now = performance.now();
      const key = e.key.toLocaleLowerCase();
      const previous = now - search.current.time < 700 ? search.current.text : "";
      const text = previous === key ? key : previous + key;
      search.current = { text, time: now };
      const start = active + (text === key ? 1 : 0);
      for (let i = 0; i < options.length; i++) {
        const index = (start + i) % options.length;
        if (options[index].label.toLocaleLowerCase().startsWith(text)) { setCursor(index); break; }
      }
    } else return;
    e.preventDefault();
    e.stopPropagation();
  };

  return <>
    <button ref={anchor} id={id} type="button" role="combobox" className={`dropdown ${className}`}
      aria-label={label} title={title} data-value={value} disabled={locked}
      aria-haspopup="listbox" aria-expanded={open} aria-controls={open ? listId : undefined}
      aria-activedescendant={open ? `${listId}-${active}` : undefined}
      onBlur={close} onClick={() => open ? close() : setCursor(active)} onKeyDown={onKeyDown}>
      <span className="dropdown-value">{options[current]?.label ?? "—"}</span>
      <svg aria-hidden width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
        <path d="m3 6 5 5 5-5" />
      </svg>
    </button>
    {open && createPortal(
      <div ref={menu} id={listId} className="dropdown-menu" role="listbox" aria-label={label}
        onMouseDown={e => e.preventDefault()}>
        {options.map((option, i) =>
          <div key={option.value} role="option" id={`${listId}-${i}`} data-value={option.value}
            aria-selected={i === current} className={active === i ? "active" : ""}
            onClick={() => choose(i)}>
            <span>{option.label}</span>
            {i === current && <svg aria-hidden width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
              <path d="m2.5 8.5 3.5 3.5 7.5-8" />
            </svg>}
          </div>)}
      </div>,
      // Keep the list in the dialog's accessibility tree, outside its scrolling content.
      anchor.current?.closest('[role="dialog"]') ?? document.body,
    )}
  </>;
}
