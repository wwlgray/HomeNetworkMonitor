/* Home Network Monitor map engine: flat (zoom/pan) + 3D globe (drag/spin/zoom), packet particles, comets, radar.
   Usage: TMMap.init(...).then(() => { TMMap.setHome(h); TMMap.setLayer(layer); TMMap.live(kind, from, to); }) */
(() => {
  // The vendor data ships with this library and is served under the host's static prefix, which
  // the host writes into window.HNM.static (the service writes it to _dashboard.js; the website's
  // Razor page writes an inline copy). No trailing slash: the fetches below join STATIC +
  // "/vendor/...", and "/" + "/vendor/..." would be "//vendor/..." - a protocol-relative URL,
  // which the CSP blocks.
  const STATIC = (window.HNM && window.HNM.static) || "";
  const M = {
    // Always the globe. The Flat button is hidden and an old saved "flat" pick is dropped, so
    // nobody is stuck on it; the flat code below stays, unreachable from the page.
    view: (() => { try { localStorage.removeItem("tm.view"); } catch { } return "globe"; })(),
    k: 1, home: null, layer: { points: [], arcs: [], shade: null, labels: [] },
    particles: [], comets: [], lastInteract: 0, dragging: false, hooks: {},
    // The globe's idle auto-spin redraws every country ~30 times a second, the heaviest thing on
    // the page. It keeps turning slowly on a desktop, pausing while a dot is hovered or the globe
    // is dragged and resuming a few seconds after. It stays off on a phone-sized screen and when
    // the system asks for less motion. On anything that is neither (a tablet, a touch laptop), a
    // few seconds of spinning are timed once the page has settled, and it stops if they run slow.
    // That timing used to start at once, inside the page's own start-up work, so even a fast
    // desktop measured "slow" and the globe stopped after a few turns.
    // spinOff says why it is off ("small", "reduced-motion", "slow"), or null while it spins.
    spin: true, spinOff: null, spinFps: null, hovering: false,
  };
  const SPIN_MIN_FPS = 25, SPIN_SAMPLE_S = 3, SPIN_SETTLE_MS = 8000;
  // A desktop: a fine pointer that can hover, on a wide screen. Its spin is never timed off.
  const DESKTOP = !!(window.matchMedia && window.matchMedia("(hover: hover) and (pointer: fine) and (min-width: 900px)").matches);
  const STARTED = performance.now();
  function spinAllowedAtStart() {
    const mq = q => window.matchMedia && window.matchMedia(q).matches;
    if (mq("(max-width: 640px)")) return "small";
    if (mq("(prefers-reduced-motion: reduce)")) return "reduced-motion";
    return null;
  }
  M.spinOff = spinAllowedAtStart(); M.spin = !M.spinOff;
  let svg, wrap, root, gAtmo, gSphere, gLand, gGrat, gStatic, gParticles, gPts, gLabels, gLive, gComets, gHome, zoom;
  let pktNodes = [];
  let W = 1000, H = 500, proj, path, baseScale = 250, num2a2 = {}, feat50, feat110, countryPaths;

  /* ------------------------------------------------------------------ setup */
  function defs() {
    const d = svg.append("defs");
    const glow = (id, sd) => {
      const f = d.append("filter").attr("id", id).attr("x", "-50%").attr("y", "-50%").attr("width", "200%").attr("height", "200%");
      f.append("feGaussianBlur").attr("stdDeviation", sd).attr("result", "b");
      const m = f.append("feMerge"); m.append("feMergeNode").attr("in", "b"); m.append("feMergeNode").attr("in", "SourceGraphic");
    };
    glow("glow", 2.2); glow("glow-strong", 4);
    // Every stop paints with a theme variable through style (an SVG attribute cannot read
    // var()), so a theme change recolours the globe without rebuilding it.
    const stop = (g, offset, color, opacity = 1) =>
      g.append("stop").attr("offset", offset).style("stop-color", color).style("stop-opacity", opacity);
    const lin = (id, a, b) => { const g = d.append("linearGradient").attr("id", id); stop(g, "0%", a); stop(g, "100%", b); };
    lin("arcGrad", "var(--bad)", "var(--warn)"); lin("arcGradT", "var(--accent-hi)", "var(--accent)");
    const rad = (id, stops) => { const g = d.append("radialGradient").attr("id", id); stops.forEach(([o, c, a]) => stop(g, o, c, a)); };
    rad("ocean", [["0%", "var(--ocean0)", 1], ["70%", "var(--ocean1)", 1], ["100%", "var(--ocean2)", 1]]);
    rad("atmo", [["78%", "var(--atmo)", 0], ["86%", "var(--atmo)", 0.28], ["93%", "var(--accent)", 0.12], ["100%", "var(--accent)", 0]]);
    const rg = d.append("linearGradient").attr("id", "radar").attr("x1", "0").attr("y1", "0").attr("x2", "1").attr("y2", "0");
    stop(rg, "0%", "var(--atmo)", 0);
    stop(rg, "100%", "var(--atmo)", 0.55);
  }

  M.init = async (svgSel, wrapSel, hooks = {}) => {
    M.hooks = hooks;
    svg = d3.select(svgSel); wrap = document.querySelector(wrapSel);
    wrap.classList.toggle("globe", M.view === "globe");
    const [t50, t110, iso] = await Promise.all([
      fetch(STATIC + "/vendor/countries-50m.json").then(r => r.json()),
      fetch(STATIC + "/vendor/countries-110m.json").then(r => r.json()),
      fetch(STATIC + "/vendor/iso-num2a2.json").then(r => r.json()),
    ]);
    num2a2 = iso;
    feat50 = topojson.feature(t50, t50.objects.countries).features.filter(f => f.id !== "010");
    feat110 = topojson.feature(t110, t110.objects.countries).features.filter(f => f.id !== "010");
    defs();
    gAtmo = svg.append("g");
    root = svg.append("g");
    gSphere = root.append("g"); gGrat = root.append("g"); gLand = root.append("g"); gStatic = root.append("g");
    gParticles = root.append("g").attr("class", "g-pkts").attr("filter", "url(#glow)");
    gPts = root.append("g"); gLabels = root.append("g");
    gLive = root.append("g"); gComets = gLive.append("g").attr("filter", "url(#glow)");
    gHome = root.append("g");

    zoom = d3.zoom().scaleExtent([1, 14])
      .filter(ev => !ev.button && (M.view === "flat" || ev.type === "wheel" || ev.type === "dblclick" || ev.type.startsWith("touch")))
      .on("zoom", onZoom);
    svg.call(zoom);
    svg.call(d3.drag().filter(ev => M.view === "globe" && !ev.button)
      .on("start", () => { M.dragging = true; wrap.classList.add("grabbing"); })
      .on("drag", ev => { turnGlobe(ev.dx, ev.dy); renderGeo(); render(); })
      .on("end", () => { M.dragging = false; M.lastInteract = performance.now(); wrap.classList.remove("grabbing"); }));
    layout(true);
    new ResizeObserver(() => { layout(false); }).observe(wrap);
    requestAnimationFrame(loop);
  };

  // Turns the globe by a pointer movement in pixels (a mouse drag, or one finger).
  function turnGlobe(dx, dy) {
    const r = proj.rotate(), s = 75 / (baseScale * M.k);
    proj.rotate([r[0] + dx * s * 3, Math.max(-75, Math.min(75, r[1] - dy * s * 3)), r[2]]);
    M.lastInteract = performance.now();
  }

  // The zoom behaviour takes every touch first and stops it there, so the drag above never sees
  // a finger. On the globe a one-finger move arrives here as a pan instead: turn the globe by
  // it, as a mouse drag does. Two fingers still pinch-zoom.
  let lastT = null;
  function onZoom(ev) {
    M.k = ev.transform.k;
    M.lastInteract = performance.now();
    const se = ev.sourceEvent, t = ev.transform, prev = lastT; lastT = t;
    if (M.view === "flat") {
      root.attr("transform", ev.transform);
      scaleMarks();
      positionStatic(); // keep arc widths/labels legible (non-scaling stroke handles width)
    } else {
      root.attr("transform", null);
      if (se && se.type === "touchmove" && se.touches && se.touches.length === 1 && prev && prev.k === t.k)
        turnGlobe(t.x - prev.x, t.y - prev.y);
      proj.scale(baseScale * M.k);
      renderGeo(); render();
    }
    M.hooks.onZoom?.(M.k);
  }

  function layout(first) {
    const box = wrap.getBoundingClientRect();
    W = Math.max(400, box.width); H = Math.max(220, box.height);
    svg.attr("viewBox", `0 0 ${W} ${H}`);
    const prevRot = proj && M.view === "globe" && proj.rotate ? proj.rotate() : null;
    if (M.view === "flat") {
      proj = d3.geoNaturalEarth1().fitExtent([[8, 10], [W - 8, H - 4]], { type: "FeatureCollection", features: feat50 });
      zoom.translateExtent([[0, 0], [W, H]]).extent([[0, 0], [W, H]]);
    } else {
      // The globe, its halo and its arcs all fit inside the box with a margin on every side, in
      // the page and in full screen. Zoom (scaleExtent from 1) only goes bigger than this.
      baseScale = globeFitScale(W, H);
      const rot = prevRot || (M.home ? [-M.home.lon - 25, -Math.max(-40, Math.min(40, M.home.lat)) * 0.7, 0] : [70, -20, 0]);
      proj = d3.geoOrthographic().scale(baseScale * M.k).translate([W / 2, H / 2]).clipAngle(90).rotate(rot).precision(0.6);
      zoom.translateExtent([[-Infinity, -Infinity], [Infinity, Infinity]]);
    }
    path = d3.geoPath(proj);
    const feats = M.view === "flat" ? feat50 : feat110;
    countryPaths = gLand.selectAll("path.country").data(feats, f => f.id).join("path").attr("class", "country");
    applyShade();
    renderGeo();
    render();
    if (first) M.lastInteract = performance.now() - 2000;
  }

  function renderGeo() {
    gGrat.selectAll("path").data([0]).join("path").attr("class", "graticule").attr("d", path(d3.geoGraticule10()));
    countryPaths.attr("d", path);
    if (M.view === "globe") {
      const [cx, cy] = proj.translate(), r = proj.scale();
      gAtmo.selectAll("circle").data([0]).join("circle").attr("cx", cx).attr("cy", cy).attr("r", r * HALO_R).attr("fill", "url(#atmo)");
      gSphere.selectAll("path").data([0]).join("path").attr("class", "sphere-fill").attr("d", path({ type: "Sphere" }));
    } else {
      gAtmo.selectAll("*").remove(); gSphere.selectAll("*").remove();
    }
  }

  // How far past the sphere things are drawn, as a multiple of its radius: the halo circle is
  // r * HALO_R, and an arc's highest point is lifted to r * (1 + ARC_LIFT_MAX) (arcPoint). The
  // glow filter blurs a few pixels beyond that, which EDGE_MARGIN covers.
  const HALO_R = 1.14, ARC_LIFT_MAX = 0.22, EDGE_MARGIN = 10, LABEL_MARGIN = 4;
  const OUTER_R = Math.max(HALO_R, 1 + ARC_LIFT_MAX);
  // The sphere's radius at zoom 1: the smaller of the box's sides, less the margin, over the
  // outermost glow. The old min(W, H) / 2.25 put the halo (0.507) and arcs (0.542 of the side)
  // past the edge (0.5), and the canvas cut them off.
  function globeFitScale(w, h) { return Math.max(40, (Math.min(w, h) / 2 - EDGE_MARGIN) / OUTER_R); }
  M.globeFitScale = globeFitScale;

  /* ------------------------------------------------------------------ geometry helpers */
  const center = () => { const r = proj.rotate(); return [-r[0], -r[1]]; };
  function visible(lonlat) { return M.view === "flat" || d3.geoDistance(lonlat, center()) < Math.PI / 2 - 0.03; }
  function P(lonlat) { if (!visible(lonlat)) return null; return proj(lonlat); }
  function ctrl(a, b) {
    const dx = b[0] - a[0], dy = b[1] - a[1], d = Math.hypot(dx, dy) || 1, k = Math.min(0.35, 40 / (d + 1) + 0.18);
    let nx = -dy / d, ny = dx / d; if (ny > 0) { nx = -nx; ny = -ny; }
    return [(a[0] + b[0]) / 2 + nx * d * k, (a[1] + b[1]) / 2 + ny * d * k];
  }
  // a geo arc. flat: screen-space quadratic bezier. globe: great circle lifted off the surface.
  function makeArc(from, to) {
    const arc = { from, to, interp: d3.geoInterpolate(from, to), dist: d3.geoDistance(from, to) };
    return arc;
  }
  function arcPoint(arc, t) {
    if (M.view === "flat") {
      if (!arc.scr) { const p0 = proj(arc.from), p1 = proj(arc.to); arc.scr = { p0, p1, c: ctrl(p0, p1) }; }
      const { p0, c, p1 } = arc.scr, u = 1 - t;
      return [u * u * p0[0] + 2 * u * t * c[0] + t * t * p1[0], u * u * p0[1] + 2 * u * t * c[1] + t * t * p1[1]];
    }
    const g = arc.interp(t);
    if (!visible(g)) return null;
    const p = proj(g), [cx, cy] = proj.translate();
    const lift = 1 + Math.sin(Math.PI * t) * Math.min(ARC_LIFT_MAX, 0.05 + arc.dist * 0.12);  // altitude
    return [cx + (p[0] - cx) * lift, cy + (p[1] - cy) * lift];
  }
  function arcD(arc) {
    if (M.view === "flat") {
      const p0 = proj(arc.from), p1 = proj(arc.to), c = ctrl(p0, p1);
      arc.scr = { p0, p1, c };
      return `M${p0[0]},${p0[1]} Q${c[0]},${c[1]} ${p1[0]},${p1[1]}`;
    }
    // sample the lifted great circle; break where it goes behind the globe
    let d = "", pen = false;
    const n = Math.max(12, Math.ceil(arc.dist * 40));
    for (let i = 0; i <= n; i++) {
      const p = arcPoint(arc, i / n);
      if (!p) { pen = false; continue; }
      d += (pen ? "L" : "M") + p[0].toFixed(1) + "," + p[1].toFixed(1); pen = true;
    }
    return d || null;
  }

  /* ------------------------------------------------------------------ data */
  M.setHome = h => {
    const changed = !M.home || !h || M.home.lat !== h.lat || M.home.lon !== h.lon;
    M.home = h;
    if (changed && proj) { if (M.view === "globe") layout(false); else render(); }
  };

  M.setLayer = layer => {
    M.layer = layer;
    M.layer.arcs.forEach(a => Object.assign(a, makeArc(a.from, a.to)));
    // packet particles: more and faster where more data flows
    M.particles = [];
    for (const a of M.layer.arcs.slice(0, 120)) {
      const n = 1 + Math.round(a.w * 3);
      for (let i = 0; i < n; i++) M.particles.push({ arc: a, t: Math.random(), v: 0.08 + 0.22 * a.w + Math.random() * 0.05, cls: a.cls });
    }
    pktNodes = gParticles.selectAll("circle").data(M.particles).join("circle")
      .attr("class", p => "pkt " + (p.cls || "")).nodes();
    applyShade();
    render();
  };

  function applyShade() {
    if (!countryPaths) return;
    const sh = M.layer.shade;
    if (!sh) { countryPaths.attr("class", "country").style("fill", null); return; }
    const max = d3.max(Object.values(sh.by)) || 1, col = d3.scaleSqrt().domain([0, max]).range([0.3, 1]);
    countryPaths.attr("class", f => "country" + (sh.by[num2a2[f.id]] ? " hot " + (sh.cls || "") : ""))
      .style("fill", f => { const n = sh.by[num2a2[f.id]]; return n ? d3.interpolateRgb(sh.from, sh.to)(col(n)) : null; });
  }

  /* ------------------------------------------------------------------ rendering */
  const markScale = () => M.view === "flat" ? 1 / Math.pow(M.k, 0.8) : Math.pow(M.k, 0.25);

  function render() {
    if (!proj) return;
    positionStatic();
    renderHome();
  }

  function positionStatic() {
    const L = M.layer, s = markScale();
    gStatic.selectAll("path").data(L.arcs).join("path")
      .attr("class", a => "arc static " + (a.cls || ""))
      .attr("d", a => arcD(a))
      .style("stroke-opacity", a => 0.1 + 0.45 * Math.sqrt(a.w))
      .style("stroke-width", a => 0.6 + 2.2 * Math.sqrt(a.w));
    const pts = L.points.map(p => ({ p, xy: P([p.lon, p.lat]) }));
    gPts.selectAll("circle").data(pts, d => d.p.key).join("circle")
      .attr("class", d => d.p.cls)
      .attr("cx", d => d.xy ? d.xy[0] : -99).attr("cy", d => d.xy ? d.xy[1] : -99)
      .attr("r", d => d.p.r * s).style("display", d => d.xy ? null : "none")
      .on("mousemove", (ev, d) => { M.hovering = true; M.hooks.onPointHover?.(ev, d.p); })
      .on("mouseleave", () => { M.hovering = false; M.lastInteract = performance.now(); M.hooks.onPointLeave?.(); })
      .on("click", (ev, d) => M.hooks.onPointClick?.(d.p));
    // labels: greedy placement in screen space, skipping any that would overlap a placed label or home
    const placed = [], homeXY = M.home ? P([M.home.lon, M.home.lat]) : null;
    const zk = M.view === "flat" ? M.k : 1;   // flat labels live inside the zoom group
    const offsets = [[14, -18, "start"], [14, 18, "start"], [-14, -18, "end"], [-14, 18, "end"]];
    const labs = [];
    for (const l of (L.labels || [])) {
      const xy = P([l.lon, l.lat]); if (!xy) continue;
      const w = Math.max(l.text.length * 6.6, (l.sub || "").length * 6) + 8, h = 26;
      for (let [dx, dy, anchor] of offsets) {
        let sx = xy[0] * zk + dx, sy = xy[1] * zk + dy;
        const box = { x: anchor === "start" ? sx : sx - w, y: sy - 12, w, h };
        // On the globe (screen space, no zoom group) a label near the edge is shifted inward so
        // the canvas never cuts it off; its leader line still runs from the dot.
        if (M.view === "globe") {
          const ox = Math.max(0, LABEL_MARGIN - box.x) - Math.max(0, box.x + w - (W - LABEL_MARGIN));
          const oy = Math.max(0, LABEL_MARGIN - box.y) - Math.max(0, box.y + h - (H - LABEL_MARGIN));
          dx += ox; dy += oy; box.x += ox; box.y += oy;
        }
        const hit = placed.some(q => box.x < q.x + q.w && box.x + box.w > q.x && box.y < q.y + q.h && box.y + box.h > q.y)
          || (homeXY && Math.hypot(homeXY[0] * zk - (box.x + w / 2), homeXY[1] * zk - (box.y + h / 2)) < 44);
        if (!hit) { placed.push(box); labs.push({ l, xy, dx, dy, anchor }); break; }
      }
    }
    // inside the zoom group a label must be scaled by 1/k to keep a constant on-screen size
    const ls = M.view === "flat" ? 1 / M.k : 1;
    gLabels.selectAll("g.lab").data(labs, d => d.l.key).join(enter => {
      const g = enter.append("g").attr("class", "lab");
      g.append("line"); g.append("text").attr("class", "t1"); g.append("text").attr("class", "t2");
      return g;
    }).attr("transform", d => `translate(${d.xy[0]},${d.xy[1]}) scale(${ls})`)
      .each(function (d) {
        const g = d3.select(this);
        g.select("line").attr("x1", 0).attr("y1", 0).attr("x2", d.dx * 0.8).attr("y2", d.dy * 0.8);
        g.select(".t1").attr("x", d.dx).attr("y", d.dy - 1).attr("text-anchor", d.anchor).text(d.l.text);
        g.select(".t2").attr("x", d.dx).attr("y", d.dy + 10).attr("text-anchor", d.anchor).text(d.l.sub || "");
      });
  }

  function renderHome() {
    const h = M.home;
    const xy = h ? P([h.lon, h.lat]) : null;
    if (!xy) { gHome.selectAll("*").remove(); return; }
    let g = gHome.select("g.home");
    if (g.empty()) {
      g = gHome.append("g").attr("class", "home");
      const rad = g.append("g").attr("class", "radar");
      for (let i = 0; i < 6; i++) rad.append("path").attr("class", "wedge")
        .attr("d", d3.arc()({ innerRadius: 0, outerRadius: 46, startAngle: i * 0.12, endAngle: (i + 1) * 0.12 + 0.01 }))
        .style("fill-opacity", 0.03 + i * 0.045);
      rad.append("line").attr("class", "edge").attr("x1", 0).attr("y1", 0)
        .attr("x2", 46 * Math.sin(0.73)).attr("y2", -46 * Math.cos(0.73));
      g.append("circle").attr("class", "radar-ring").attr("r", 46);
      g.append("circle").attr("class", "home-ring").attr("r", 5);
      g.append("circle").attr("class", "home-ring r2").attr("r", 5);
      g.append("circle").attr("class", "home-dot").attr("r", 4.5);
      g.append("text").attr("class", "home-lab").attr("x", 9).attr("y", -9).text("HOME");
    }
    g.attr("transform", `translate(${xy[0]},${xy[1]}) scale(${markScale()})`);
  }

  /* ------------------------------------------------------------------ live events */
  // kind: "flow" (home -> remote, cyan), "in" (attacker -> home, red), "out" (LAN -> blocked remote, amber)
  M.live = (kind, from, to) => {
    if (!proj || document.hidden || M.comets.length > 40) return;
    const arc = makeArc(from, to);
    M.comets.push({ arc, t: 0, v: 0.55 + Math.random() * 0.2, kind, trail: [] });
    const a = arcPoint(arc, 0); if (a) ping(a, kind === "flow" ? "var(--accent-hi)" : kind === "out" ? "var(--warn)" : "var(--bad)");
  };
  function ping([x, y], color) {
    gLive.append("circle").attr("class", "ping").attr("cx", x).attr("cy", y).attr("r", 2).style("stroke", color)
      .transition().duration(1100).ease(d3.easeCubicOut).attr("r", 18 * markScale()).style("opacity", 0).remove();
  }

  /* ------------------------------------------------------------------ animation loop */
  let last = performance.now(), geoAcc = 0, sampleT = 0, sampleN = 0;
  function loop(now) {
    const rawDt = (now - last) / 1000, dt = Math.min(0.1, rawDt); last = now;
    if (!document.hidden && proj) {
      // globe auto-spin when idle (see M.spin)
      if (M.spin && M.view === "globe" && !M.dragging && !M.hovering && now - M.lastInteract > 4000) {
        const r = proj.rotate(); proj.rotate([r[0] + dt * 4, r[1], r[2]]);
        geoAcc += dt;
        if (geoAcc > 1 / 30) { geoAcc = 0; renderGeo(); render(); }
        // Time the first seconds of spinning, once. A gap over half a second (a background tab
        // coming back, a debugger) is not a slow frame and is left out.
        if (!DESKTOP && M.spinFps === null && now - STARTED > SPIN_SETTLE_MS && rawDt < 0.5) {
          sampleT += rawDt; sampleN++;
          if (sampleT >= SPIN_SAMPLE_S) {
            M.spinFps = Math.round(sampleN / sampleT);
            if (M.spinFps < SPIN_MIN_FPS) { M.spin = false; M.spinOff = "slow"; }
          }
        }
      }
      // packet particles (nodes are created once in setLayer; only positions change per frame)
      const s = markScale(), r = (1.6 * s).toFixed(2);
      for (let i = 0; i < M.particles.length; i++) {
        const p = M.particles[i], n = pktNodes[i]; if (!n) continue;
        p.t += p.v * dt; if (p.t > 1) p.t -= 1;
        const xy = arcPoint(p.arc, p.t);
        if (!xy) { n.setAttribute("r", 0); continue; }
        n.setAttribute("cx", xy[0].toFixed(1)); n.setAttribute("cy", xy[1].toFixed(1)); n.setAttribute("r", r);
        n.setAttribute("opacity", (Math.sin(Math.PI * p.t) * 0.9 + 0.1).toFixed(2));
      }
      // comets with trails
      const done = [];
      for (const c of M.comets) {
        c.t += c.v * dt;
        const xy = arcPoint(c.arc, Math.min(1, c.t));
        c.trail.unshift(xy); if (c.trail.length > 14) c.trail.pop();
        if (c.t >= 1) { done.push(c); const end = arcPoint(c.arc, 1); if (end) ping(end, "var(--atmo)"); }
        if (!c.node) {
          c.node = gComets.append("g").attr("class", "comet " + c.kind);
          c.tail = c.node.append("path").attr("class", "tail").node();
          c.head = c.node.append("circle").attr("class", "head").node();
        }
        const pts = c.trail.filter(Boolean);
        c.tail.setAttribute("d", pts.length > 1 ? "M" + pts.map(p => p[0].toFixed(1) + "," + p[1].toFixed(1)).join("L") : "");
        c.tail.style.strokeWidth = 2.4 * s;
        if (pts[0]) { c.head.setAttribute("cx", pts[0][0].toFixed(1)); c.head.setAttribute("cy", pts[0][1].toFixed(1)); c.head.setAttribute("r", (2.6 * s).toFixed(2)); }
        else c.head.setAttribute("r", 0);
      }
      if (done.length) { done.forEach(c => c.node?.remove()); M.comets = M.comets.filter(c => !done.includes(c)); }
    }
    requestAnimationFrame(loop);
  }

  function scaleMarks() { render(); }

  /* ------------------------------------------------------------------ controls */
  M.setView = v => {
    M.view = v; try { localStorage.setItem("tm.view", v); } catch { }
    M.k = 1; svg.call(zoom.transform, d3.zoomIdentity); root.attr("transform", null);
    M.comets.forEach(c => c.node?.remove()); M.comets = []; gLive.selectAll(".ping").remove();
    M.layer.arcs.forEach(a => { delete a.scr; });
    proj = null; wrap.classList.toggle("globe", v === "globe");
    layout(true);
  };
  M.zoomBy = f => svg.transition().duration(350).call(zoom.scaleBy, f);
  M.reset = () => {
    svg.transition().duration(500).call(zoom.transform, d3.zoomIdentity);
    if (M.view === "globe" && M.home) { proj.rotate([-M.home.lon - 25, -M.home.lat * 0.7, 0]); renderGeo(); render(); }
  };
  M.flyTo = (lon, lat) => {
    if (M.view === "globe") {
      const r0 = proj.rotate(), r1 = [-lon, -lat * 0.8, 0], i = d3.interpolate(r0, r1);
      M.lastInteract = performance.now() + 4000;
      d3.transition().duration(900).tween("rot", () => t => { proj.rotate(i(t)); renderGeo(); render(); });
    } else {
      const [x, y] = proj([lon, lat]), k = Math.max(M.k, 3);
      svg.transition().duration(800).call(zoom.transform, d3.zoomIdentity.translate(W / 2 - k * x, H / 2 - k * y).scale(k));
    }
  };
  window.TMMap = M;
})();
