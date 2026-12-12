'use strict';
// A graph of code for the Roslyn C# tab: projects, folders, types or the neighbors of one symbol.
// Layout runs once per data change (force, or fixed columns for a neighborhood). Pan, zoom, drag and hover
// only move or restyle what is drawn: no animation loop, no rebuild on hover.

/* exported CodeGraph, GRAPH_PALETTE */
const GRAPH_PALETTE = ['#5e81f4', '#2fb89a', '#e0a43b', '#c86bd8', '#e5725f', '#7fb347', '#4fb3d9', '#d9739c', '#9a8cf0', '#c9b458'];

class CodeGraph {
  /**
   * onClick(node, event), onOpen(node) (double click), onBackground().
   */
  constructor(svg, { onClick, onOpen, onBackground } = {}) {
    this.svg = svg;
    this.onClick = onClick || (() => {});
    this.onOpen = onOpen || (() => {});
    this.onBackground = onBackground || (() => {});
    this.view = { x: 0, y: 0, k: 1 };
    this.nodes = [];
    this.edges = [];
    this.selected = null;
    this.hover = null;
    this.ns = 'http://www.w3.org/2000/svg';
    const defs = this.el('defs');
    for (const [id, cls] of [['arrow', 'g-arrow'], ['arrow-hot', 'g-arrow hot']]) {
      const m = this.el('marker', { id, viewBox: '0 0 10 10', refX: 9, refY: 5, markerWidth: 7, markerHeight: 7, orient: 'auto-start-reverse', markerUnits: 'userSpaceOnUse' });
      m.append(this.el('path', { d: 'M 0 1 L 10 5 L 0 9 z', class: cls }));
      defs.append(m);
    }
    this.root = this.el('g');
    this.colLayer = this.el('g', { class: 'g-cols' });
    this.edgeLayer = this.el('g', { class: 'g-edges' });
    this.nodeLayer = this.el('g', { class: 'g-nodes' });
    this.root.append(this.colLayer, this.edgeLayer, this.nodeLayer);
    svg.append(defs, this.root);
    this.wire();
  }

  el(tag, attrs = {}) {
    const e = document.createElementNS(this.ns, tag);
    for (const [k, v] of Object.entries(attrs)) if (v !== undefined && v !== null) e.setAttribute(k, v);
    return e;
  }

  /**
   * nodes: { id, label, sub?, tip?, r, color, badge?, ring?, x?, y?, fixed? }
   * edges: { a, b, w (weight), tip?, kind? }
   * opts: { layout: 'force' | 'columns', columns?: [{ x, title }], labels: 'all' | 'auto' }
   */
  setData(nodes, edges, opts = {}) {
    this.opts = opts;
    this.nodes = nodes.map((n) => ({ ...n, x: n.x || 0, y: n.y || 0 }));
    this.byId = new Map(this.nodes.map((n) => [n.id, n]));
    this.edges = edges.filter((e) => this.byId.has(e.a) && this.byId.has(e.b) && e.a !== e.b);
    this.neighbors = new Map(this.nodes.map((n) => [n.id, new Set()]));
    for (const e of this.edges) {
      this.neighbors.get(e.a).add(e.b);
      this.neighbors.get(e.b).add(e.a);
    }
    this.maxW = Math.max(1, ...this.edges.map((e) => e.w || 1));
    this.hover = null;
    this.looseTitle = null;
    if (opts.layout !== 'columns') this.layout();
    this.build();
    this.fit();
  }

  layout() {
    // nodes without a single line go in rows below: in the force layout they only drift away
    const loose = this.nodes.filter((n) => !this.neighbors.get(n.id).size);
    const N = this.nodes.filter((n) => this.neighbors.get(n.id).size);
    this.forceLayout(N);
    if (!loose.length) return;
    const ys = N.length ? N.map((n) => n.y + n.r) : [0];
    const xs = N.length ? N.map((n) => n.x) : [0];
    const y0 = Math.max(...ys) + 90;
    const width = Math.max(600, Math.max(...xs) - Math.min(...xs));
    const per = Math.max(4, Math.floor(width / 120));
    const x0 = (Math.max(...xs) + Math.min(...xs)) / 2 - ((Math.min(per, loose.length) - 1) * 120) / 2;
    loose.sort((a, b) => b.r - a.r || (a.label < b.label ? -1 : 1)).forEach((n, i) => {
      n.x = x0 + (i % per) * 120;
      n.y = y0 + Math.floor(i / per) * 62;
    });
    this.looseTitle = { x: x0 + ((Math.min(per, loose.length) - 1) * 120) / 2, y: y0 - 34, title: `no links here (${loose.length})` };
  }

  forceLayout(N) {
    if (!N.length) return;
    // seed: a sunflower spiral, the biggest nodes in the middle, so the same data settles the same way
    const order = [...N].sort((a, b) => b.r - a.r || (a.id < b.id ? -1 : 1));
    order.forEach((n, i) => {
      const a = i * 2.39996;
      const d = 34 * Math.sqrt(i + 0.5);
      n.x = Math.cos(a) * d;
      n.y = Math.sin(a) * d;
    });
    const E = this.edges.map((e) => ({ a: this.byId.get(e.a), b: this.byId.get(e.b), w: 0.02 + 0.06 * Math.log1p(e.w || 1) / Math.log1p(this.maxW) }));
    const iters = N.length > 200 ? 140 : N.length > 80 ? 220 : 320;
    const repel = N.length > 150 ? 3200 : N.length > 50 ? 5000 : 7000;
    for (let it = 0; it < iters; it++) {
      const t = 1 - it / iters;
      for (let i = 0; i < N.length; i++) {
        const a = N[i];
        for (let j = i + 1; j < N.length; j++) {
          const b = N[j];
          let dx = a.x - b.x;
          let dy = a.y - b.y;
          let d2 = dx * dx + dy * dy;
          if (d2 < 0.01) {
            dx = (i % 7) - 3 + 0.1;
            dy = (j % 5) - 2 + 0.1;
            d2 = dx * dx + dy * dy;
          }
          const min = a.r + b.r + 26;
          const f = (repel * t) / d2 + (d2 < min * min ? 0.6 : 0);
          const d = Math.sqrt(d2);
          const fx = (dx / d) * f * Math.min(d, 40);
          const fy = (dy / d) * f * Math.min(d, 40);
          a.x += fx;
          a.y += fy;
          b.x -= fx;
          b.y -= fy;
        }
      }
      for (const e of E) {
        const dx = e.b.x - e.a.x;
        const dy = e.b.y - e.a.y;
        const d = Math.sqrt(dx * dx + dy * dy) || 1;
        const len = 130 + e.a.r + e.b.r;
        const f = ((d - len) / d) * e.w;
        e.a.x += dx * f;
        e.a.y += dy * f;
        e.b.x -= dx * f;
        e.b.y -= dy * f;
      }
      for (const n of N) {
        n.x *= 0.992;
        n.y *= 0.992;
      }
    }
  }

  // ---------------------------------------------------------------- drawing

  edgePath(e) {
    const a = this.byId.get(e.a);
    const b = this.byId.get(e.b);
    const dx = b.x - a.x;
    const dy = b.y - a.y;
    const d = Math.sqrt(dx * dx + dy * dy) || 1;
    // stop at the circles, bend a little so a→b and b→a do not overlap
    const x1 = a.x + (dx / d) * a.r;
    const y1 = a.y + (dy / d) * a.r;
    const x2 = b.x - (dx / d) * (b.r + 2);
    const y2 = b.y - (dy / d) * (b.r + 2);
    const bend = Math.min(40, d * 0.12);
    const mx = (x1 + x2) / 2 - (dy / d) * bend;
    const my = (y1 + y2) / 2 + (dx / d) * bend;
    return `M ${x1} ${y1} Q ${mx} ${my} ${x2} ${y2}`;
  }

  build() {
    // columns (titles over the neighborhood layout)
    this.colLayer.replaceChildren(
      ...([...(this.opts.columns || []), ...(this.looseTitle && this.opts.layout !== 'columns' ? [this.looseTitle] : [])].map((c) => {
        const t = this.el('text', { x: c.x, y: c.y, class: 'g-col' });
        t.textContent = c.title;
        return t;
      })),
    );
    this.edgeEls = new Map();
    this.edgeLayer.replaceChildren(
      ...this.edges.map((e, i) => {
        const width = 0.8 + 4 * Math.sqrt((e.w || 1) / this.maxW);
        const p = this.el('path', { d: this.edgePath(e), class: `g-edge${e.kind ? ` ${e.kind}` : ''}`, 'stroke-width': width.toFixed(2), 'marker-end': 'url(#arrow)' });
        if (e.tip) p.append(Object.assign(this.el('title'), { textContent: e.tip }));
        this.edgeEls.set(i, p);
        return p;
      }),
    );
    this.nodeEls = new Map();
    const many = this.nodes.length > 60;
    this.nodeLayer.replaceChildren(
      ...this.nodes.map((n) => {
        const g = this.el('g', { class: `g-node${n.cls ? ` ${n.cls}` : ''}`, transform: `translate(${n.x},${n.y})`, 'data-id': n.id });
        g.append(this.el('circle', { r: n.r, class: 'g-dot', style: `--c:${n.color}` }));
        if (n.ring) g.append(this.el('circle', { r: n.r + 4, class: `g-ring ${n.ring}` }));
        if (n.badge) {
          const b = this.el('text', { class: 'g-badge', dy: '0.35em', style: `font-size:${Math.max(9, Math.min(16, n.r * 0.8))}px` });
          b.textContent = n.badge;
          g.append(b);
        }
        const t = this.el('text', { y: n.r + 13, class: `g-label${n.big ? ' big' : ''}` });
        t.textContent = n.label.length > 36 ? `${n.label.slice(0, 35)}…` : n.label;
        g.append(t);
        if (n.sub) {
          const s = this.el('text', { y: n.r + 25, class: 'g-sub' });
          s.textContent = n.sub;
          g.append(s);
        }
        if (n.tip) g.append(Object.assign(this.el('title'), { textContent: n.tip }));
        g.classList.toggle('quiet', many && !n.big);
        this.nodeEls.set(n.id, g);
        return g;
      }),
    );
    this.restyle();
    this.applyView();
  }

  /** Highlight only: classes change, nothing is rebuilt. */
  restyle() {
    if (!this.nodeEls) return;
    const focus = this.hover || this.selected;
    const near = focus ? this.neighbors.get(focus) || new Set() : null;
    const showAll = this.view.k > 0.85 || this.nodes.length <= 60;
    for (const [id, g] of this.nodeEls) {
      const on = !focus || id === focus || near.has(id);
      g.classList.toggle('dim', !on);
      g.classList.toggle('sel', id === this.selected);
      g.classList.toggle('lit', !!focus && on);
      g.classList.toggle('nolabel', !showAll && !(focus && on) && !this.byId.get(id).big);
    }
    this.edges.forEach((e, i) => {
      const p = this.edgeEls.get(i);
      const on = focus && (e.a === focus || e.b === focus);
      p.classList.toggle('hot', !!on);
      p.classList.toggle('dim', !!focus && !on);
      p.setAttribute('marker-end', on ? 'url(#arrow-hot)' : 'url(#arrow)');
    });
  }

  applyView() {
    this.root.setAttribute('transform', `translate(${this.view.x},${this.view.y}) scale(${this.view.k})`);
  }

  fit() {
    if (!this.nodes.length) return;
    const xs = this.nodes.map((n) => n.x);
    const ys = this.nodes.map((n) => n.y);
    const pad = 70;
    const [x0, x1, y0, y1] = [Math.min(...xs) - pad - 40, Math.max(...xs) + pad + 40, Math.min(...ys) - pad, Math.max(...ys) + pad];
    const w = this.svg.clientWidth || 800;
    const h = this.svg.clientHeight || 600;
    const k = Math.min(1.25, Math.max(0.15, Math.min(w / (x1 - x0), h / (y1 - y0))));
    this.view = { k, x: w / 2 - ((x0 + x1) / 2) * k, y: h / 2 - ((y0 + y1) / 2) * k };
    this.applyView();
    this.restyle();
  }

  setSelected(id) {
    this.selected = id && this.byId && this.byId.has(id) ? id : null;
    this.restyle();
  }

  moveNode(n) {
    this.nodeEls.get(n.id).setAttribute('transform', `translate(${n.x},${n.y})`);
    this.edges.forEach((e, i) => {
      if (e.a === n.id || e.b === n.id) this.edgeEls.get(i).setAttribute('d', this.edgePath(e));
    });
  }

  // ---------------------------------------------------------------- input

  wire() {
    const svg = this.svg;
    let drag = null;
    let lastClick = { id: null, at: 0 };
    const pt = (e) => {
      const r = svg.getBoundingClientRect();
      return { x: e.clientX - r.left, y: e.clientY - r.top };
    };
    svg.addEventListener('pointerdown', (e) => {
      if (e.button !== 0) return;
      const g = e.target.closest('.g-node');
      const p = pt(e);
      drag = g ? { node: this.byId.get(g.dataset.id), sx: p.x, sy: p.y, moved: false } : { pan: { ...this.view }, sx: p.x, sy: p.y, moved: false };
      svg.setPointerCapture(e.pointerId);
    });
    svg.addEventListener('pointermove', (e) => {
      const p = pt(e);
      if (!drag) {
        const g = e.target.closest('.g-node');
        const id = g ? g.dataset.id : null;
        if (id !== this.hover) {
          this.hover = id;
          this.restyle();
        }
        return;
      }
      const dx = p.x - drag.sx;
      const dy = p.y - drag.sy;
      if (Math.abs(dx) + Math.abs(dy) > 3) drag.moved = true;
      if (!drag.moved) return;
      if (drag.node) {
        drag.node.x = (p.x - this.view.x) / this.view.k;
        drag.node.y = (p.y - this.view.y) / this.view.k;
        this.moveNode(drag.node);
      } else {
        this.view.x = drag.pan.x + dx;
        this.view.y = drag.pan.y + dy;
        this.applyView();
      }
    });
    svg.addEventListener('pointerup', (e) => {
      if (drag && !drag.moved) {
        if (drag.node) {
          const now = Date.now();
          if (lastClick.id === drag.node.id && now - lastClick.at < 350) {
            lastClick = { id: null, at: 0 };
            this.onOpen(drag.node);
          } else {
            lastClick = { id: drag.node.id, at: now };
            this.onClick(drag.node, e);
          }
        } else this.onBackground();
      }
      drag = null;
    });
    svg.addEventListener('pointerleave', () => {
      if (this.hover) {
        this.hover = null;
        this.restyle();
      }
    });
    svg.addEventListener(
      'wheel',
      (e) => {
        e.preventDefault();
        const p = pt(e);
        const k = Math.min(4, Math.max(0.1, this.view.k * Math.exp(-e.deltaY * 0.0015)));
        const wx = (p.x - this.view.x) / this.view.k;
        const wy = (p.y - this.view.y) / this.view.k;
        const labels = this.view.k > 0.85 !== k > 0.85;
        this.view = { k, x: p.x - wx * k, y: p.y - wy * k };
        this.applyView();
        if (labels) this.restyle();
      },
      { passive: false },
    );
  }
}
