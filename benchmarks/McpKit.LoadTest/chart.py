# Draws docs/images/tool-latency.svg from the 2026-11-22 load test table in docs/performance.md.
# Run: python benchmarks/McpKit.LoadTest/chart.py
import pathlib

CLIENTS = [1, 8, 32, 64]
RESULTS = {  # clients: (http calls/s, mcp calls/s, http p50, mcp p50)
    1: (7233, 2025, 0.13, 0.48),
    8: (16985, 13669, 0.43, 0.57),
    32: (16232, 10452, 1.82, 2.86),
    64: (14666, 11024, 4.11, 5.73),
}
HTTP, MCP = "#bdbab2", "#ff5a5f"
INK, MUTED, GRID, SURFACE = "#f2f0eb", "#bdbab2", "#3a3a3a", "#1e1e1e"
MONO = "'IBM Plex Mono', ui-monospace, Consolas, monospace"
W, H = 1000, 440


def panel(x0, title, top, values, fmt):
    left, width, base, height = x0 + 50, 380, 350, 230
    out = [f'<text x="{x0}" y="78" fill="{INK}" font-size="16" font-weight="600">{title}</text>']
    for step in range(5):
        v = top * step / 4
        y = base - height * step / 4
        out.append(f'<line x1="{left}" x2="{left + width}" y1="{y}" y2="{y}" stroke="{GRID}" stroke-width="1"/>')
        out.append(f'<text x="{left - 8}" y="{y + 4}" fill="{MUTED}" font-size="11" text-anchor="end">{fmt(v)}</text>')
    group, bar = width / len(CLIENTS), 30
    for i, clients in enumerate(CLIENTS):
        cx = left + group * i + group / 2
        for j, (value, colour) in enumerate(zip(values(clients), (HTTP, MCP))):
            h = height * value / top
            x = cx - bar - 1 + j * (bar + 2)
            out.append(f'<path d="M{x},{base} v{-(h - 4):.1f} q0,-4 4,-4 h{bar - 8} q4,0 4,4 v{h - 4:.1f} z" fill="{colour}">'
                       f'<title>{clients} clients, {"MCP get_account" if j else "HTTP GET"}: {fmt(value)}</title></path>')
            out.append(f'<text x="{x + bar / 2}" y="{base - h - 6:.1f}" fill="{INK}" font-size="11" text-anchor="middle">{fmt(value)}</text>')
        out.append(f'<text x="{cx}" y="{base + 20}" fill="{MUTED}" font-size="12" text-anchor="middle">{clients}</text>')
    out.append(f'<text x="{left + width / 2}" y="{base + 42}" fill="{MUTED}" font-size="12" text-anchor="middle">concurrent clients</text>')
    return out


body = [
    f'<rect width="{W}" height="{H}" rx="8" fill="{SURFACE}"/>',
    f'<text x="40" y="38" fill="{INK}" font-size="18" font-weight="600">get_account as an MCP tool vs the same endpoint over HTTP</text>',
    f'<rect x="640" y="26" width="12" height="12" rx="2" fill="{HTTP}"/><text x="658" y="37" fill="{INK}" font-size="13">HTTP GET</text>',
    f'<rect x="750" y="26" width="12" height="12" rx="2" fill="{MCP}"/><text x="768" y="37" fill="{INK}" font-size="13">MCP get_account</text>',
    *panel(40, "Median latency, ms (lower is better)", 6, lambda c: RESULTS[c][2:], lambda v: f"{v:.2f}"),
    *panel(530, "Calls per second (higher is better)", 20000, lambda c: RESULTS[c][:2], lambda v: f"{v / 1000:.1f}k" if v else "0"),
    f'<text x="40" y="{H - 14}" fill="{MUTED}" font-size="11">.NET 10, Release, stateless server, client and server on one 16-core machine, 2000 calls per client. Table in docs/performance.md.</text>',
]
svg = (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {W} {H}" width="{W}" height="{H}" font-family="{MONO}" '
       f'role="img" aria-label="Median latency and calls per second for HTTP GET and the MCP get_account tool at 1, 8, 32 and 64 clients">\n'
       + "\n".join(body) + "\n</svg>\n")
target = pathlib.Path(__file__).resolve().parents[2] / "docs" / "images" / "tool-latency.svg"
target.parent.mkdir(parents=True, exist_ok=True)
target.write_text(svg, encoding="utf-8")
print(target)
