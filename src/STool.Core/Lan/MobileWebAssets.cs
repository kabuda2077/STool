namespace STool.Core.Lan;

/// <summary>
/// Self-contained zero-CDN Mobile Companion Web UI (DESIGN.md §5.4):
/// - Independent touch scale: >= 44px buttons, 16px / 44px inputs (prevents iOS Safari zoom).
/// - Zero polling: live SSE /api/events subscription.
/// - Auto-consumes #pair= one-time QR token and wipes URL hash immediately via history.replaceState.
/// - Supports all 3 states: Unpaired (6-digit code + Remember switch), Connected (expandable 44px per-file + ZIP download, file/folder upload, active cancel), Disconnected/Reconnect.
/// </summary>
public static class MobileWebAssets
{
    public const string IndexHtml = """
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />
  <title>STool 局域网传输</title>
  <style>
    :root {
      --bg: #F4F4F6;
      --surface: #FFFFFF;
      --subtle: #F8F8FA;
      --control: #EFEFF3;
      --border: #E2E2E8;
      --divider: #ECECF1;
      --text: #18181D;
      --sec: #484852;
      --muted: #666672;
      --hint: #70707C;
      --accent: #0066CC;
      --accent-hover: #0055AD;
      --accent-soft: #EDF5FD;
      --success: #15803D;
      --success-soft: #ECFDF3;
      --warning: #B45309;
      --warning-soft: #FFFBEB;
      --danger: #C9372C;
      --danger-soft: #FEF2F2;
    }
    * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
    body {
      margin: 0;
      background: var(--bg);
      color: var(--text);
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", "Microsoft YaHei UI", sans-serif;
      font-size: 14px;
      line-height: 1.45;
    }
    .shell {
      max-width: 520px;
      margin: 0 auto;
      padding: 16px 14px 80px;
    }
    .topbar {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-bottom: 14px;
      padding: 0 2px;
    }
    .brand { font-size: 18px; font-weight: 700; letter-spacing: -0.02em; }
    .brand .dot { color: var(--accent); }
    .badge {
      display: inline-flex; align-items: center; gap: 6px;
      height: 24px; padding: 0 9px; border-radius: 6px;
      font-size: 12px; background: var(--control); color: var(--muted);
    }
    .badge.ok { background: var(--success-soft); color: var(--success); }
    .badge.warn { background: var(--warning-soft); color: var(--warning); }
    .badge.err { background: var(--danger-soft); color: var(--danger); }
    .bdot { width: 6px; height: 6px; border-radius: 50%; background: currentColor; }
    .card {
      background: var(--surface);
      border: 1px solid var(--border);
      border-radius: 12px;
      padding: 16px;
      margin-bottom: 12px;
    }
    .section-title {
      font-size: 12px; font-weight: 700; color: var(--muted);
      margin: 0 0 8px 4px;
    }
    .btn {
      display: inline-flex; align-items: center; justify-content: center;
      min-height: 44px; padding: 0 16px; border-radius: 10px;
      font-size: 14px; font-weight: 400; border: 1px solid transparent;
      cursor: pointer; text-decoration: none; width: 100%;
    }
    .btn-primary { background: var(--accent); color: #FFF; }
    .btn-primary:active { background: var(--accent-hover); }
    .btn-secondary { background: var(--surface); color: var(--text); border-color: var(--border); }
    .btn-secondary:active { background: var(--control); }
    .btn-subtle { background: var(--control); color: var(--text); }
    .btn-danger { background: var(--danger-soft); color: var(--danger); border-color: #F2B8B5; }
    .btn-row { display: grid; grid-template-columns: 1fr 1fr; gap: 10px; }
    .input {
      width: 100%; height: 44px; padding: 0 14px;
      font-size: 16px; border-radius: 10px;
      border: 1px solid var(--border); background: var(--surface); color: var(--text);
      outline: none; font-variant-numeric: tabular-nums;
    }
    .input:focus { border-color: var(--accent); box-shadow: 0 0 0 3px rgba(0,102,204,0.14); }
    .switch-row {
      display: flex; align-items: center; justify-content: space-between;
      min-height: 44px; margin: 12px 0;
    }
    .switch {
      position: relative; width: 42px; height: 24px; border-radius: 12px;
      background: #D6D6DF; border: none; padding: 0; cursor: pointer;
      transition: background 0.16s;
    }
    .switch.on { background: #18181D; }
    .switch::after {
      content: ""; position: absolute; top: 3px; left: 3px;
      width: 18px; height: 18px; border-radius: 50%; background: #FFF;
      transition: transform 0.16s;
    }
    .switch.on::after { transform: translateX(18px); }
    .item-row {
      margin: 0 -16px; padding: 12px 16px; border-bottom: 1px solid var(--divider);
    }
    .item-row:last-child { border-bottom: none; padding-bottom: 0; }
    .item-row:first-child { padding-top: 0; }
    .fname {
      font-size: 14px; color: var(--text); overflow-wrap: anywhere; word-break: break-word;
    }
    .meta { font-size: 12px; color: var(--muted); margin-top: 3px; font-variant-numeric: tabular-nums; }
    .prog-track {
      height: 5px; border-radius: 3px; background: var(--control);
      overflow: hidden; margin: 10px 0;
    }
    .prog-bar { height: 100%; background: var(--accent); transition: width 0.15s; }
    .sub-list { margin: 10px -16px 0; padding: 8px 16px 0; border-top: 1px solid var(--divider); }
    .sub-file {
      display: flex; align-items: center; justify-content: space-between; gap: 10px;
      min-height: 44px; margin: 0 -16px; padding: 6px 16px; border-bottom: 1px solid var(--divider);
    }
    .sub-file:last-child { border-bottom: none; }
    .sub-dl {
      flex-shrink: 0; display: inline-flex; align-items: center; justify-content: center;
      min-height: 44px; padding: 0 14px; border-radius: 6px;
      background: var(--control); color: var(--text); text-decoration: none; font-size: 13px;
    }
    .empty { text-align: center; color: var(--hint); padding: 20px 8px; font-size: 13px; }
    .hidden { display: none !important; }
    .toast {
      position: fixed; left: 50%; bottom: 24px; transform: translateX(-50%);
      max-width: calc(100vw - 32px); padding: 8px 14px; border-radius: 6px;
      background: var(--surface); border: 1px solid var(--border);
      box-shadow: 0 6px 20px rgba(24,24,29,0.14); font-size: 13px;
      display: inline-flex; align-items: center; gap: 7px; z-index: 99;
      opacity: 0; pointer-events: none; transition: opacity 0.18s;
    }
    .toast.show { opacity: 1; }
  </style>
</head>
<body>
  <div class="shell">
    <div class="topbar">
      <div class="brand">STool<span class="dot">.</span></div>
      <div id="conn-badge" class="badge"><span class="bdot"></span><span id="conn-text">连接中</span></div>
    </div>

    <!-- STATE 1: Unpaired -->
    <div id="view-pair" class="hidden">
      <div class="card">
        <div style="font-size:15px;font-weight:700;margin-bottom:6px;">输入电脑端 6 位配对码</div>
        <div style="font-size:12.5px;color:var(--muted);margin-bottom:14px;">仅同一局域网设备可建立会话</div>
        <input id="code-input" class="input" type="tel" inputmode="numeric" maxlength="7" placeholder="例如 482 915" autocomplete="one-time-code" />
        <div class="switch-row">
          <span style="font-size:14px;">记住此设备</span>
          <button id="remember-switch" type="button" class="switch on" role="switch" aria-checked="true"></button>
        </div>
        <button id="pair-btn" type="button" class="btn btn-primary">连接</button>
      </div>
    </div>

    <!-- STATE 2: Connected -->
    <div id="view-main" class="hidden">
      <div class="section-title">发送到电脑</div>
      <div class="card">
        <div class="btn-row">
          <button id="pick-folder-btn" type="button" class="btn btn-secondary">选文件夹</button>
          <button id="pick-files-btn" type="button" class="btn btn-primary">选文件</button>
        </div>
        <input id="file-input" type="file" multiple class="hidden" />
        <input id="folder-input" type="file" webkitdirectory multiple class="hidden" />
        <div id="upload-card" class="hidden" style="margin:12px -16px 0;padding:12px 16px 0;border-top:1px solid var(--divider);">
          <div id="upload-name" class="fname"></div>
          <div id="upload-meta" class="meta"></div>
          <div class="prog-track"><div id="upload-bar" class="prog-bar" style="width:0%"></div></div>
          <button id="upload-cancel-btn" type="button" class="btn btn-danger">取消上传</button>
        </div>
      </div>

      <div id="active-section" class="hidden">
        <div class="section-title">进行中</div>
        <div id="active-list" class="card"></div>
      </div>

      <div class="section-title">来自电脑的文件</div>
      <div id="waiting-list" class="card">
        <div class="empty">等待电脑端拖入或选择文件</div>
      </div>
    </div>

    <!-- STATE 3: Disconnected -->
    <div id="view-offline" class="hidden">
      <div class="card" style="text-align:center;padding:28px 16px;">
        <div style="font-size:15px;font-weight:700;margin-bottom:6px;">与电脑连接已断开</div>
        <div style="font-size:13px;color:var(--muted);margin-bottom:16px;">请确认电脑端 STool 局域网传输仍处于开启状态</div>
        <button id="reconnect-btn" type="button" class="btn btn-primary">重新连接</button>
      </div>
    </div>
  </div>

  <div id="toast" class="toast"><span id="toast-dot" class="bdot hidden"></span><span id="toast-text"></span></div>

  <script>
    let csrfToken = '';
    let rememberDevice = true;
    let eventSource = null;
    let activeXhr = null;
    let expandedBundles = new Set();

    const $ = id => document.getElementById(id);

    function showToast(msg, tone = 'normal') {
      $('toast-text').textContent = msg;
      const dot = $('toast-dot');
      if (tone === 'warn' || tone === 'danger') {
        dot.classList.remove('hidden');
        dot.style.background = tone === 'danger' ? 'var(--danger)' : 'var(--warning)';
      } else {
        dot.classList.add('hidden');
      }
      $('toast').classList.add('show');
      clearTimeout(window.__toastT);
      window.__toastT = setTimeout(() => $('toast').classList.remove('show'), 2400);
    }

    function fmtBytes(b) {
      if (b < 1024) return b + ' B';
      if (b < 1048576) return (b / 1024).toFixed(1) + ' KB';
      if (b < 1073741824) return (b / 1048576).toFixed(1) + ' MB';
      return (b / 1073741824).toFixed(2) + ' GB';
    }

    function setView(name) {
      $('view-pair').classList.toggle('hidden', name !== 'pair');
      $('view-main').classList.toggle('hidden', name !== 'main');
      $('view-offline').classList.toggle('hidden', name !== 'offline');
      const badge = $('conn-badge');
      badge.className = 'badge' + (name === 'main' ? ' ok' : name === 'offline' ? ' err' : ' warn');
      $('conn-text').textContent = name === 'main' ? '已连接' : name === 'offline' ? '已断开' : '等待配对';
    }

    async function bootstrap() {
      const hash = window.location.hash || '';
      const m = hash.match(/pair=([a-fA-F0-9]+)/);
      if (m) {
        // Immediately wipe one-time QR token from browser URL bar & history.
        history.replaceState(null, '', window.location.pathname + window.location.search);
        try {
          const r = await fetch('/api/pair/qr', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ token: m[1], remember: true })
          });
          if (r.ok) {
            const data = await r.json();
            csrfToken = data.csrfToken || '';
            enterConnected();
            return;
          }
        } catch {}
      }

      try {
        const res = await fetch('/api/status');
        if (!res.ok) { setView('offline'); return; }
        const st = await res.json();
        if (st.authenticated) {
          csrfToken = st.csrfToken || '';
          enterConnected();
        } else {
          setView('pair');
        }
      } catch {
        setView('offline');
      }
    }

    function enterConnected() {
      setView('main');
      connectSse();
    }

    function connectSse() {
      if (eventSource) { eventSource.close(); eventSource = null; }
      eventSource = new EventSource('/api/events');
      eventSource.onmessage = ev => {
        try {
          const snap = JSON.parse(ev.data);
          renderSnapshot(snap);
        } catch {}
      };
      eventSource.onerror = () => {
        if (eventSource) { eventSource.close(); eventSource = null; }
        setView('offline');
      };
    }

    function esc(s) {
      return String(s || '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
    }

    function renderSnapshot(snap) {
      const active = snap.activeTransfers || [];
      $('active-section').classList.toggle('hidden', active.length === 0);
      if (active.length > 0) {
        $('active-list').innerHTML = active.map(t => {
          const pct = Math.round((t.progressRatio || 0) * 100);
          const dir = t.direction === 0 ? '来自电脑' : '上传至电脑';
          const spd = t.bytesPerSecond > 0 ? ' · ' + fmtBytes(t.bytesPerSecond) + '/s' : '';
          return `
            <div class="item-row">
              <div class="fname">${esc(t.displayName)}</div>
              <div class="meta">${dir} · ${fmtBytes(t.transferredBytes)} / ${fmtBytes(t.totalBytes)} (${pct}%)${spd}</div>
              <div class="prog-track"><div class="prog-bar" style="width:${pct}%"></div></div>
              <button type="button" class="btn btn-danger" onclick="cancelTransfer('${esc(t.id)}')">取消</button>
            </div>`;
        }).join('');
      }

      const waiting = (snap.waitingTransfers || []).filter(t => t.direction === 0);
      if (waiting.length === 0) {
        $('waiting-list').innerHTML = '<div class="empty">等待电脑端拖入或选择文件</div>';
        return;
      }

      $('waiting-list').innerHTML = waiting.map(t => {
        const isBundle = !!t.isBundle && t.files && t.files.length > 1;
        const isOpen = expandedBundles.has(t.id);
        let subHtml = '';
        if (isBundle && isOpen) {
          subHtml = '<div class="sub-list">' + t.files.map(f => `
            <div class="sub-file">
              <div style="min-width:0;">
                <div class="fname" style="font-size:13px;">${esc(f.relativePath)}</div>
                <div class="meta">${fmtBytes(f.sizeBytes)}</div>
              </div>
              <a class="sub-dl" href="/api/files/${encodeURIComponent(t.id)}/item/${f.index}" download>下载</a>
            </div>`).join('') + '</div>';
        }
        return `
          <div class="item-row">
            <div class="fname">${esc(t.displayName)}</div>
            <div class="meta">${fmtBytes(t.totalBytes)}${isBundle ? ' · ' + t.fileCount + ' 个文件' : ''}</div>
            <div style="margin-top:10px;display:flex;gap:8px;">
              ${isBundle ? `<button type="button" class="btn btn-secondary" style="width:auto;flex-shrink:0;" onclick="toggleBundle('${esc(t.id)}')">${isOpen ? '收起' : '逐文件'}</button>` : ''}
              <a class="btn btn-primary" href="/api/files/${encodeURIComponent(t.id)}/download" download>${isBundle ? '打包下载 (.zip)' : '下载'}</a>
            </div>
            ${subHtml}
          </div>`;
      }).join('');
    }

    window.toggleBundle = id => {
      if (expandedBundles.has(id)) expandedBundles.delete(id);
      else expandedBundles.add(id);
      fetch('/api/state').then(r => r.ok ? r.json() : null).then(s => { if (s) renderSnapshot(s); }).catch(() => {});
    };

    window.cancelTransfer = async id => {
      try {
        await fetch('/api/transfers/' + encodeURIComponent(id) + '/cancel', {
          method: 'POST',
          headers: { 'X-STool-Csrf': csrfToken }
        });
        showToast('已取消传输');
      } catch {}
    };

    $('remember-switch').addEventListener('click', () => {
      rememberDevice = !rememberDevice;
      $('remember-switch').classList.toggle('on', rememberDevice);
      $('remember-switch').setAttribute('aria-checked', String(rememberDevice));
    });

    $('pair-btn').addEventListener('click', async () => {
      const code = ($('code-input').value || '').replace(/\D/g, '');
      if (code.length !== 6) { showToast('请输入 6 位数字配对码', 'warn'); return; }
      try {
        const r = await fetch('/api/pair/code', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ code, remember: rememberDevice })
        });
        if (!r.ok) { showToast('配对码不正确', 'danger'); return; }
        const data = await r.json();
        csrfToken = data.csrfToken || '';
        enterConnected();
        showToast('已连接电脑');
      } catch {
        setView('offline');
      }
    });

    $('reconnect-btn').addEventListener('click', bootstrap);
    $('pick-files-btn').addEventListener('click', () => $('file-input').click());
    $('pick-folder-btn').addEventListener('click', () => $('folder-input').click());

    $('file-input').addEventListener('change', ev => uploadFiles(ev.target.files));
    $('folder-input').addEventListener('change', ev => uploadFiles(ev.target.files));

    $('upload-cancel-btn').addEventListener('click', () => {
      if (activeXhr) { activeXhr.abort(); activeXhr = null; }
      $('upload-card').classList.add('hidden');
      showToast('已取消上传');
    });

    async function uploadFiles(fileList) {
      if (!fileList || fileList.length === 0) return;
      const files = Array.from(fileList);
      $('file-input').value = '';
      $('folder-input').value = '';

      for (const f of files) {
        const rel = f.webkitRelativePath || f.name;
        const ok = await uploadSingleFile(f, rel);
        if (!ok) break;
      }
    }

    function uploadSingleFile(file, relPath) {
      return new Promise(resolve => {
        $('upload-card').classList.remove('hidden');
        $('upload-name').textContent = relPath;
        $('upload-meta').textContent = '0 B / ' + fmtBytes(file.size);
        $('upload-bar').style.width = '0%';

        const xhr = new XMLHttpRequest();
        activeXhr = xhr;
        xhr.open('POST', '/api/upload?path=' + encodeURIComponent(relPath));
        xhr.setRequestHeader('X-STool-Csrf', csrfToken);
        xhr.upload.onprogress = ev => {
          if (ev.lengthComputable && ev.total > 0) {
            const pct = Math.round((ev.loaded / ev.total) * 100);
            $('upload-bar').style.width = pct + '%';
            $('upload-meta').textContent = fmtBytes(ev.loaded) + ' / ' + fmtBytes(ev.total) + ' (' + pct + '%)';
          }
        };
        xhr.onload = () => {
          activeXhr = null;
          $('upload-card').classList.add('hidden');
          if (xhr.status >= 200 && xhr.status < 300) {
            showToast('已发送：' + file.name);
            resolve(true);
          } else {
            showToast('发送失败（' + xhr.status + '）', 'danger');
            resolve(false);
          }
        };
        xhr.onerror = () => {
          activeXhr = null;
          $('upload-card').classList.add('hidden');
          showToast('上传中断', 'danger');
          resolve(false);
        };
        xhr.onabort = () => {
          activeXhr = null;
          $('upload-card').classList.add('hidden');
          resolve(false);
        };
        xhr.send(file);
      });
    }

    bootstrap();
  </script>
</body>
</html>
""";
}
