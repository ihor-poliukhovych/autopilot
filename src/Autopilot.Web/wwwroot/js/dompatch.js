// Brings a drawn tree up to a newly built one without replacing the nodes that stay, so the focus, a selection and the
// scroll position survive a refresh. Nodes are matched by data-key, data-project or data-part, else by tag and class.
// The class of a named node is patched like any attribute.
// It moves no event listeners, so it is for markup made of links and text.

const childrenOf = el => [...(el.childNodes ?? el.children)];
const isText = node => !node.tagName;
const attributesOf = el => (el.attributes ? [...el.attributes].map(a => [a.name, a.value]) : Object.entries(el.attrs));

function keyOf(node) {
  if (isText(node)) return `#text|${node.textContent}`; // a text that changed is a new node
  const own = node.getAttribute('data-key') ?? node.getAttribute('data-project') ?? node.getAttribute('data-part');
  return `${node.tagName}|${own ?? node.className}`; // a named node keeps its place when its classes change
}

function patchNode(old, next) {
  if (isText(old)) return;
  const wanted = new Map(attributesOf(next));
  for (const [name] of attributesOf(old)) if (!wanted.has(name)) old.removeAttribute(name);
  for (const [name, value] of wanted) if (old.getAttribute(name) !== value) old.setAttribute(name, value);
  if (old.className !== next.className) old.className = next.className;
  patchChildren(old, childrenOf(next));
}

/** Makes the children of parent equal to the given new nodes, keeping every node that still matches. */
export function patchChildren(parent, nodes) {
  const pool = new Map();
  for (const child of childrenOf(parent)) {
    const key = keyOf(child);
    if (!pool.has(key)) pool.set(key, []);
    pool.get(key).push(child);
  }
  const wanted = nodes.map(node => {
    const old = pool.get(keyOf(node))?.shift();
    if (!old) return node;
    patchNode(old, node);
    return old;
  });
  for (const rest of pool.values()) for (const node of rest) node.remove();
  wanted.forEach((node, i) => {
    const current = childrenOf(parent);
    if (current[i] === node) return;
    if (i === 0) {
      node.remove();
      parent.prepend(node);
    }
    else current[i - 1].after(node);
  });
}
