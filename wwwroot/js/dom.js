// The only way the client creates elements. File names come from the server and may be hostile
// ("<img src=x onerror=...>.txt" is a legal name), so text is always inserted as text, never parsed as HTML.

const PROPS = new Set(['value', 'checked', 'disabled', 'selected']);

/**
 * h(tag, props, ...children) -> Element.
 *  props: on* functions -> addEventListener; 'class' -> className; 'dataset' -> Object.assign(el.dataset, v);
 *  'value' | 'checked' | 'disabled' | 'selected' -> set as PROPERTIES (live state); true -> empty attribute;
 *  null/undefined/false -> skipped; everything else -> setAttribute(k, String(v)).
 *  children: nested arrays flattened; null/undefined/false skipped; strings become TEXT.
 */
export function h(tag, props, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (v == null || v === false) continue;      // still allows { onclick: cond && handler }
    if (k.startsWith('on')) {
      // A string here would become an inline handler: script compiled from data. Fail loudly instead.
      if (typeof v !== 'function') throw new TypeError(`h(${tag}): ${k} must be a function, got ${typeof v}`);
      el.addEventListener(k.slice(2).toLowerCase(), v);
    }
    else if (PROPS.has(k)) el[k] = v;            // live state, not the default-value attribute
    else if (k === 'class') el.className = v;
    else if (k === 'dataset') Object.assign(el.dataset, v);
    else if (v === true) el.setAttribute(k, '');
    else el.setAttribute(k, String(v));
  }
  // append() turns strings into Text nodes — never parsed as HTML.
  el.append(...children.flat(Infinity).filter(c => c != null && c !== false));
  return el;
}
