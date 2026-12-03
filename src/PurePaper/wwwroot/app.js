(function () {
  const pending = new Map();
  let reqCounter = 0;

  const state = {
    settings: null,
    items: [],
    activeItem: null,
    isPlaying: false,
    isPausedByPerf: false,
    pauseReason: '',
    monitors: [],
    workshopPath: '',
    scanResult: null,
    selectedWorkshopIds: new Set(),
    activeFilter: 'all',
    searchQuery: '',
    activeScanSubTab: 'safe',
    isMigrating: false,
    thumbQueueRunning: false,
    lastPlaybackError: ''
  };

  function rpc(type, payload = {}) {
    return new Promise((resolve, reject) => {
      const id = 'req_' + (++reqCounter);
      pending.set(id, { resolve, reject });
      window.chrome.webview.postMessage({ id, type, payload });
    });
  }

  window.chrome.webview.addEventListener('message', (event) => {
    const msg = event.data;
    if (!msg) return;

    if (msg.replyTo && pending.has(msg.replyTo)) {
      const { resolve, reject } = pending.get(msg.replyTo);
      pending.delete(msg.replyTo);
      if (msg.error) reject(new Error(msg.error));
      else resolve(msg.data);
      return;
    }

    if (msg.event === 'stateChanged' && msg.data) {
      applySnapshot(msg.data);
    } else if (msg.event === 'migrateProgress' && msg.data) {
      updateMigrateProgress(msg.data);
    }
  });

  function showToast(text, kind = 'ok', ms = 3800) {
    const box = document.getElementById('toastContainer');
    const div = document.createElement('div');
    div.className = `toast ${kind}`;
    div.textContent = text;
    box.appendChild(div);
    setTimeout(() => {
      div.style.opacity = '0';
      div.style.transition = 'opacity 0.25s ease';
      setTimeout(() => div.remove(), 260);
    }, ms);
  }

  function formatBytes(bytes) {
    if (!bytes || bytes <= 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB'];
    let i = 0;
    let val = bytes;
    while (val >= 1024 && i < units.length - 1) {
      val /= 1024;
      i++;
    }
    return `${val.toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
  }

  function thumbUrlFor(item) {
    if (!item || !item.thumbnailFileName) return null;
    return `https://thumbs.purepaper.local/${encodeURIComponent(item.thumbnailFileName)}`;
  }

  function applyTheme(theme) {
    const normalized = theme === 'emeraldObsidian' ? 'emeraldObsidian' : 'rainbowStarCat';
    document.documentElement.dataset.theme = normalized;
    const tag = document.getElementById('brandThemeTag');
    if (tag) {
      tag.textContent = normalized === 'emeraldObsidian' ? '· 经典净壁' : '✦ 彩虹星猫';
    }
  }

  function applySnapshot(data) {
    if (data.settings) {
      state.settings = data.settings;
      applyTheme(state.settings.theme || 'rainbowStarCat');
    }
    if (Array.isArray(data.items)) state.items = data.items;
    if ('activeItem' in data) state.activeItem = data.activeItem;
    if ('isPlaying' in data) state.isPlaying = data.isPlaying;
    if ('isPausedByPerf' in data) state.isPausedByPerf = data.isPausedByPerf;
    if ('pauseReason' in data) state.pauseReason = data.pauseReason || '';
    if (Array.isArray(data.monitors)) state.monitors = data.monitors;
    if ('workshopPath' in data && data.workshopPath !== undefined) {
      state.workshopPath = data.workshopPath || '';
      document.getElementById('workshopPathInput').value = state.workshopPath;
      document.getElementById('navMigratePill').hidden = !state.workshopPath;
    }

    const weBanner = document.getElementById('weRunningBanner');
    weBanner.hidden = !(data.isWallpaperEngineRunning && !sessionStorage.getItem('dismissWeBanner'));

    if (data.lastPlaybackError && data.lastPlaybackError !== state.lastPlaybackError) {
      state.lastPlaybackError = data.lastPlaybackError;
      showToast(data.lastPlaybackError, 'danger', 6000);
    } else if (data.lastPlaybackError === '') {
      state.lastPlaybackError = '';
    }

    renderLibrary();
    renderSettings();
    renderPlayerBar();
    updateCounters();
    scheduleThumbnailExtraction();
  }

  function updateCounters() {
    document.getElementById('navLibraryCount').textContent = state.items.length;
    const blocked = state.settings?.blockedThreatCount ?? 0;
    document.getElementById('sidebarBlockedCount').textContent = blocked;
    document.getElementById('securityBlockedNum').textContent = blocked;

    const cta = document.getElementById('emptyMigrateCta');
    cta.hidden = !(state.items.length === 0 && !!state.workshopPath);
  }

  function renderLibrary() {
    const grid = document.getElementById('wallpaperGrid');
    const empty = document.getElementById('libraryEmptyState');
    const q = state.searchQuery.trim().toLowerCase();

    const filtered = state.items.filter((item) => {
      if (state.activeFilter === 'video' && item.mediaKind !== 'video') return false;
      if (state.activeFilter === 'image' && item.mediaKind !== 'image') return false;
      if (state.activeFilter === 'favorite' && !item.isFavorite) return false;
      if (!q) return true;
      return (item.title || '').toLowerCase().includes(q)
        || (item.extension || '').toLowerCase().includes(q)
        || (item.sourceWorkshopId || '').toLowerCase().includes(q);
    });

    grid.innerHTML = '';
    empty.hidden = filtered.length > 0;

    for (const item of filtered) {
      const isActive = state.activeItem && state.activeItem.id === item.id;
      const card = document.createElement('div');
      card.className = `wp-card${isActive ? ' active-wallpaper' : ''}`;

      const thumb = thumbUrlFor(item);
      const extLabel = (item.extension || '').replace('.', '').toUpperCase() || (item.mediaKind === 'video' ? 'MP4' : 'IMG');
      const modeLabel = item.storageMode === 'copied' ? '本地脱管' : '原地引用';

      card.innerHTML = `
        <div class="wp-cover">
          ${thumb
            ? `<img src="${thumb}" alt="" loading="lazy" />`
            : `<div class="wp-cover-placeholder"><span>${item.mediaKind === 'video' ? '🎬' : '🖼️'}</span><span>${item.mediaKind === 'video' ? '视频壁纸（生成封面中）' : '图片壁纸'}</span></div>`}
          <div class="wp-badges">
            <div class="badge-group">
              <span class="tag-chip">${extLabel}</span>
              <span class="tag-chip ${item.storageMode === 'copied' ? 'copied' : ''}">${modeLabel}</span>
            </div>
            ${isActive ? '<span class="tag-chip live">使用中</span>' : ''}
          </div>
          <div class="wp-overlay">
            <div class="wp-overlay-actions">
              <button class="btn-apply-mini" data-action="apply">${isActive ? '重新应用' : '设为壁纸'}</button>
              <button class="btn-card-icon fav ${item.isFavorite ? 'is-fav' : ''}" data-action="fav" title="收藏">${item.isFavorite ? '★' : '☆'}</button>
              <button class="btn-card-icon" data-action="folder" title="打开文件位置">📂</button>
              <button class="btn-card-icon danger" data-action="delete" title="移除壁纸">🗑</button>
            </div>
          </div>
        </div>
        <div class="wp-info">
          <div class="wp-title" title="${escapeHtml(item.title)}">${escapeHtml(item.title)}</div>
          <div class="wp-meta">
            <span>${formatBytes(item.fileSizeBytes)}</span>
            <span>${item.sourceWorkshopId ? '来源 #' + item.sourceWorkshopId : '本地导入'}</span>
          </div>
        </div>
      `;

      card.addEventListener('click', async (e) => {
        const btn = e.target.closest('[data-action]');
        const action = btn ? btn.dataset.action : 'apply';
        e.stopPropagation();

        try {
          if (action === 'apply') {
            const res = await rpc('applyWallpaper', { wallpaperId: item.id });
            applySnapshot(res);
            showToast(`已切换桌面壁纸：${item.title}`);
          } else if (action === 'fav') {
            const res = await rpc('toggleFavorite', { wallpaperId: item.id });
            applySnapshot(res);
          } else if (action === 'folder') {
            await rpc('openFolder', { wallpaperId: item.id });
          } else if (action === 'delete') {
            const res = await rpc('deleteWallpaper', { wallpaperId: item.id });
            applySnapshot(res);
            showToast(`已移除「${item.title}」`);
          }
        } catch (err) {
          showToast(err.message, 'danger');
        }
      });

      grid.appendChild(card);
    }
  }

  function setHidden(el, shouldHide) {
    if (!el) return;
    el.toggleAttribute('hidden', !!shouldHide);
  }

  function renderPlayerBar() {
    const npThumb = document.getElementById('npThumb');
    const npTitle = document.getElementById('npTitle');
    const npDot = document.getElementById('npStatusDot');
    const npText = document.getElementById('npStatusText');
    const iconPlay = document.getElementById('iconPlay');
    const iconPause = document.getElementById('iconPause');

    if (!state.activeItem) {
      const isRainbow = (document.documentElement.dataset.theme || 'rainbowStarCat') === 'rainbowStarCat';
      npThumb.innerHTML = isRainbow
        ? '<img src="assets/hakimi-avatar.png" alt="哈基米" />'
        : '<span>🖼️</span>';
      npTitle.textContent = '尚未设置桌面壁纸';
      npDot.className = 'status-dot';
      npText.textContent = '空闲待命中 · 点击任意壁纸卡片即可应用';
      setHidden(iconPlay, false);
      setHidden(iconPause, true);
    } else {
      const thumb = thumbUrlFor(state.activeItem);
      npThumb.innerHTML = thumb
        ? `<img src="${thumb}" alt="" />`
        : `<span>${state.activeItem.mediaKind === 'video' ? '🎬' : '🖼️'}</span>`;
      npTitle.textContent = state.activeItem.title;

      if (state.isPausedByPerf) {
        npDot.className = 'status-dot amber';
        npText.textContent = state.pauseReason || '性能守护已自动暂停';
      } else if (state.isPlaying) {
        const isRainbow = (document.documentElement.dataset.theme || 'rainbowStarCat') === 'rainbowStarCat';
        npDot.className = 'status-dot green';
        npText.textContent = isRainbow
          ? '彩虹星猫硬件渲染中 ✦ 零木马纯媒体模式'
          : '桌面底层硬件渲染中 · 零木马纯媒体模式';
      } else {
        npDot.className = 'status-dot';
        npText.textContent = '已手动暂停';
      }

      const activeRunning = state.isPlaying && !state.isPausedByPerf;
      setHidden(iconPlay, activeRunning);
      setHidden(iconPause, !activeRunning);
    }

    const muted = state.settings?.muted ?? true;
    const volPct = Math.round((state.settings?.volume ?? 0.3) * 100);
    setHidden(document.getElementById('iconVolOn'), muted);
    setHidden(document.getElementById('iconVolMute'), !muted);
    document.getElementById('volumeSlider').value = volPct;
    document.getElementById('volLabel').textContent = muted ? '静音' : `${volPct}%`;
  }

  function renderSettings() {
    if (!state.settings) return;
    document.getElementById('settingTheme').value = state.settings.theme || 'rainbowStarCat';
    document.getElementById('settingPauseRule').value = state.settings.pauseRule || 'fullscreenOnly';
    document.getElementById('settingScaleMode').value = state.settings.scaleMode || 'cover';
    document.getElementById('settingPlaybackRate').value = String(state.settings.playbackRate ?? 1);
    document.getElementById('settingLibraryPath').value = state.settings.libraryPath || '';
    document.getElementById('settingMinimizeToTray').checked = state.settings.minimizeToTrayOnClose !== false;
    document.getElementById('settingAutoStart').checked = !!state.settings.autoStart;

    const monSelect = document.getElementById('settingMonitor');
    monSelect.innerHTML = '';
    const defaultOpt = document.createElement('option');
    defaultOpt.value = '';
    defaultOpt.textContent = '主显示器（自动跟随）';
    monSelect.appendChild(defaultOpt);
    for (const m of state.monitors) {
      const opt = document.createElement('option');
      opt.value = m.deviceName;
      opt.textContent = `${m.friendlyName}${m.isPrimary ? ' [主屏]' : ''} (${m.width}×${m.height})`;
      monSelect.appendChild(opt);
    }
    monSelect.value = state.settings.targetMonitorDeviceName || '';
  }

  // 小红车扫描结果渲染
  function renderScanResult() {
    const res = state.scanResult;
    if (!res) return;

    document.getElementById('scanStatsRow').hidden = false;
    document.getElementById('migrateControls').hidden = false;

    document.getElementById('statSafeCount').textContent = res.safeItems.length;
    const totalSafeBytes = res.safeItems.reduce((acc, x) => acc + (x.fileSizeBytes || 0), 0);
    document.getElementById('statSafeDesc').textContent = `已验真纯媒体（合计 ${formatBytes(totalSafeBytes)}）`;
    document.getElementById('statThreatCount').textContent = res.threatItems.length;
    document.getElementById('statSkippedCount').textContent = res.skippedItems.length;

    document.getElementById('subTabSafeNum').textContent = res.safeItems.length;
    document.getElementById('subTabThreatNum').textContent = res.threatItems.length;
    document.getElementById('subTabSkippedNum').textContent = res.skippedItems.length;

    renderScanListRows();
  }

  function renderScanListRows() {
    const res = state.scanResult;
    const box = document.getElementById('scanListContainer');
    box.innerHTML = '';

    if (!res) return;

    if (state.activeScanSubTab === 'safe') {
      if (res.safeItems.length === 0) {
        box.innerHTML = '<div class="empty-state"><h3>未发现可迁移的纯视频/图片壁纸</h3><p>该目录下可能只有 .pkg 场景包，请切换「跳过明细」查看。</p></div>';
      } else {
        for (const item of res.safeItems) {
          const row = document.createElement('div');
          row.className = 'scan-row';
          const checked = state.selectedWorkshopIds.has(item.workshopId);
          const previewUrl = item.previewRelativeUrl ? `https://workshop-preview.purepaper.local/${item.previewRelativeUrl}` : null;

          row.innerHTML = `
            <input type="checkbox" ${checked ? 'checked' : ''} ${item.alreadyImported ? 'disabled' : ''} />
            ${previewUrl
              ? `<img class="scan-thumb" src="${previewUrl}" alt="" loading="lazy" />`
              : `<div class="scan-thumb">${item.mediaKind === 'video' ? '🎬' : '🖼️'}</div>`}
            <div class="scan-info">
              <div class="scan-title">${escapeHtml(item.title)}</div>
              <div class="scan-meta">#${item.workshopId} · ${(item.extension || '').toUpperCase()} · ${formatBytes(item.fileSizeBytes)} · ${escapeHtml(item.reason)}</div>
            </div>
            <span class="scan-status-pill ${item.alreadyImported ? 'imported' : 'ready'}">${item.alreadyImported ? '已迁移' : '安全可迁'}</span>
          `;

          const cb = row.querySelector('input[type="checkbox"]');
          cb.addEventListener('change', () => {
            if (cb.checked) state.selectedWorkshopIds.add(item.workshopId);
            else state.selectedWorkshopIds.delete(item.workshopId);
            updateSelectedMigrateCount();
          });

          box.appendChild(row);
        }
      }
    } else if (state.activeScanSubTab === 'threat') {
      if (res.threatItems.length === 0) {
        box.innerHTML = '<div class="empty-state"><div class="empty-emoji">🛡️</div><h3>未检测到可执行威胁文件</h3><p>你当前的小红车壁纸文件夹里干干净净，没有发现 .exe 或伪装病毒！</p></div>';
      } else {
        for (const t of res.threatItems) {
          const row = document.createElement('div');
          row.className = 'scan-row';
          row.innerHTML = `
            <div class="scan-thumb">⚠️</div>
            <div class="scan-info">
              <div class="scan-title">${escapeHtml(t.title)}</div>
              <div class="scan-meta">#${t.workshopId} · ${escapeHtml(t.filePath)}</div>
            </div>
            <span class="scan-status-pill threat">${escapeHtml(t.threatReason)}</span>
          `;
          box.appendChild(row);
        }
      }
    } else {
      if (res.skippedItems.length === 0) {
        box.innerHTML = '<div class="empty-state"><h3>没有跳过的项目</h3></div>';
      } else {
        for (const s of res.skippedItems) {
          const row = document.createElement('div');
          row.className = 'scan-row';
          row.innerHTML = `
            <div class="scan-thumb">🧩</div>
            <div class="scan-info">
              <div class="scan-title">${escapeHtml(s.title)}</div>
              <div class="scan-meta">#${s.workshopId} · 类型：${escapeHtml(s.declaredType || '未知')}</div>
            </div>
            <span class="scan-status-pill skipped">${escapeHtml(s.reason)}</span>
          `;
          box.appendChild(row);
        }
      }
    }

    updateSelectedMigrateCount();
  }

  function updateSelectedMigrateCount() {
    document.getElementById('selectedMigrateCount').textContent = state.selectedWorkshopIds.size;
    document.getElementById('btnStartMigrate').disabled = state.isMigrating || state.selectedWorkshopIds.size === 0;
  }

  function updateMigrateProgress(p) {
    const wrap = document.getElementById('migrateProgressWrap');
    wrap.hidden = false;
    const pct = p.total > 0 ? Math.round((p.current / p.total) * 100) : 0;
    document.getElementById('migrateProgressLabel').textContent = `(${p.current}/${p.total}) ${p.title}：${p.message}`;
    document.getElementById('migrateProgressPct').textContent = `${pct}%`;
    document.getElementById('migrateProgressFill').style.width = `${pct}%`;
  }

  // 离屏视频首帧抽图队列
  async function scheduleThumbnailExtraction() {
    if (state.thumbQueueRunning) return;
    const missing = state.items.filter(x => x.mediaKind === 'video' && !x.thumbnailFileName);
    if (missing.length === 0) return;

    state.thumbQueueRunning = true;
    try {
      for (const item of missing) {
        try {
          const srcInfo = await rpc('requestThumbnailSource', { wallpaperId: item.id });
          if (!srcInfo?.url) continue;
          const dataUrl = await captureVideoFrame(srcInfo.url);
          if (dataUrl) {
            const saved = await rpc('saveThumbnail', { wallpaperId: item.id, dataUrl });
            if (saved?.thumbnailFileName) {
              item.thumbnailFileName = saved.thumbnailFileName;
              renderLibrary();
              renderPlayerBar();
            }
          }
        } catch {
          // 跳过个别编码特殊的视频抽帧
        }
      }
    } finally {
      state.thumbQueueRunning = false;
    }
  }

  function captureVideoFrame(url) {
    return new Promise((resolve) => {
      const video = document.getElementById('thumbVideo');
      const canvas = document.getElementById('thumbCanvas');
      let done = false;

      const finish = (val) => {
        if (done) return;
        done = true;
        video.pause();
        video.removeAttribute('src');
        video.load();
        resolve(val);
      };

      const timer = setTimeout(() => finish(null), 6000);

      video.onloadeddata = () => {
        try {
          const targetTime = Math.min(0.6, (video.duration || 1) * 0.15);
          video.currentTime = isFinite(targetTime) ? targetTime : 0;
        } catch {
          clearTimeout(timer);
          finish(null);
        }
      };

      video.onseeked = () => {
        try {
          const w = 480;
          const ratio = (video.videoHeight || 270) / (video.videoWidth || 480);
          const h = Math.max(160, Math.round(w * ratio));
          canvas.width = w;
          canvas.height = h;
          const ctx = canvas.getContext('2d');
          ctx.drawImage(video, 0, 0, w, h);
          const dataUrl = canvas.toDataURL('image/jpeg', 0.82);
          clearTimeout(timer);
          finish(dataUrl);
        } catch {
          clearTimeout(timer);
          finish(null);
        }
      };

      video.onerror = () => {
        clearTimeout(timer);
        finish(null);
      };

      video.src = url;
      video.load();
    });
  }

  function switchTab(tabName) {
    document.querySelectorAll('.nav-item').forEach(b => b.classList.toggle('active', b.dataset.tab === tabName));
    document.querySelectorAll('.tab-panel').forEach(p => p.classList.toggle('active', p.id === `tab-${tabName}`));
  }

  function handleImportReport(res) {
    if (!res) return;
    applySnapshot(res);
    if (res.importedCount > 0) {
      showToast(`成功导入 ${res.importedCount} 张壁纸！`, 'ok');
    }
    if (res.blockedMessages && res.blockedMessages.length > 0) {
      for (const msg of res.blockedMessages.slice(0, 3)) {
        showToast(`🛡️ 安全拦截：${msg}`, 'danger', 5500);
      }
    }
    if (res.importedCount === 0 && (!res.blockedMessages || res.blockedMessages.length === 0) && res.duplicateCount > 0) {
      showToast(`所选的 ${res.duplicateCount} 个文件已在壁纸库中`, 'warn');
    }
  }

  function bindEvents() {
    document.querySelectorAll('.nav-item').forEach(btn => {
      btn.addEventListener('click', () => switchTab(btn.dataset.tab));
    });

    document.getElementById('btnDismissWeBanner').addEventListener('click', () => {
      sessionStorage.setItem('dismissWeBanner', '1');
      document.getElementById('weRunningBanner').hidden = true;
    });

    document.getElementById('btnJumpToMigrate').addEventListener('click', () => {
      switchTab('migrate');
      document.getElementById('btnScanWorkshop').click();
    });

    document.getElementById('searchInput').addEventListener('input', (e) => {
      state.searchQuery = e.target.value;
      renderLibrary();
    });

    document.querySelectorAll('#filterPills .pill').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('#filterPills .pill').forEach(p => p.classList.remove('active'));
        btn.classList.add('active');
        state.activeFilter = btn.dataset.filter;
        renderLibrary();
      });
    });

    document.getElementById('btnImportFiles').addEventListener('click', async () => {
      try {
        const res = await rpc('pickFiles');
        handleImportReport(res);
      } catch (err) {
        showToast(err.message, 'danger');
      }
    });

    // 全窗体拖拽导入（通过 WebView2 postMessageWithAdditionalObjects 拿硬盘真实路径）
    const dropZone = document.getElementById('dropZone');
    document.addEventListener('dragover', (e) => {
      e.preventDefault();
      dropZone.classList.add('drag-over');
    });
    document.addEventListener('dragleave', (e) => {
      if (e.relatedTarget === null) dropZone.classList.remove('drag-over');
    });
    document.addEventListener('drop', (e) => {
      e.preventDefault();
      dropZone.classList.remove('drag-over');
      if (e.dataTransfer?.files?.length) {
        const id = 'req_' + (++reqCounter);
        pending.set(id, {
          resolve: (data) => handleImportReport(data),
          reject: (err) => showToast(err.message, 'danger')
        });
        window.chrome.webview.postMessageWithAdditionalObjects(
          { id, type: 'dropFiles', payload: {} },
          e.dataTransfer.files
        );
      }
    });

    // 小红车搬家事件
    document.getElementById('btnPickWorkshopFolder').addEventListener('click', async () => {
      try {
        const res = await rpc('pickWorkshopFolder');
        if (res?.workshopPath) {
          state.workshopPath = res.workshopPath;
          document.getElementById('workshopPathInput').value = res.workshopPath;
        }
      } catch (err) {
        showToast(err.message, 'danger');
      }
    });

    document.getElementById('btnScanWorkshop').addEventListener('click', async () => {
      const btn = document.getElementById('btnScanWorkshop');
      btn.disabled = true;
      btn.textContent = '正在扫描体检...';
      try {
        const res = await rpc('scanWorkshop', { path: state.workshopPath });
        state.scanResult = res;
        state.selectedWorkshopIds.clear();
        for (const item of res.safeItems) {
          if (!item.alreadyImported) state.selectedWorkshopIds.add(item.workshopId);
        }
        renderScanResult();
        showToast(`体检完成：${res.totalFolders} 个目录中发现 ${res.safeItems.length} 个安全可迁移纯媒体壁纸`);
      } catch (err) {
        showToast(err.message, 'danger');
      } finally {
        btn.disabled = false;
        btn.textContent = '立即安全体检扫描';
      }
    });

    document.querySelectorAll('input[name="migrateStorageMode"]').forEach(radio => {
      radio.addEventListener('change', () => {
        document.querySelectorAll('.radio-card').forEach(c => c.classList.remove('active'));
        radio.closest('.radio-card').classList.add('active');
      });
    });

    document.querySelectorAll('#scanSubTabs .sub-tab').forEach(btn => {
      btn.addEventListener('click', () => {
        document.querySelectorAll('#scanSubTabs .sub-tab').forEach(t => t.classList.remove('active'));
        btn.classList.add('active');
        state.activeScanSubTab = btn.dataset.subtab;
        renderScanListRows();
      });
    });

    document.getElementById('btnSelectUnimported').addEventListener('click', () => {
      if (!state.scanResult) return;
      state.selectedWorkshopIds.clear();
      for (const item of state.scanResult.safeItems) {
        if (!item.alreadyImported) state.selectedWorkshopIds.add(item.workshopId);
      }
      renderScanListRows();
    });

    document.getElementById('btnStartMigrate').addEventListener('click', async () => {
      if (!state.scanResult || state.selectedWorkshopIds.size === 0 || state.isMigrating) return;
      const mode = document.querySelector('input[name="migrateStorageMode"]:checked')?.value || 'copied';
      const chosen = state.scanResult.safeItems.filter(x => state.selectedWorkshopIds.has(x.workshopId));

      state.isMigrating = true;
      updateSelectedMigrateCount();
      try {
        const res = await rpc('migrateWorkshop', { items: chosen, storageMode: mode });
        applySnapshot(res);
        // 重新刷新扫描状态标记
        const updated = await rpc('scanWorkshop', { path: state.workshopPath });
        state.scanResult = updated;
        state.selectedWorkshopIds.clear();
        renderScanResult();
        showToast(`搬家完成！成功迁移 ${res.importedCount} 个壁纸${mode === 'copied' ? '（已安全复制脱管）' : '（已原地引用）'}`, 'ok', 4500);
      } catch (err) {
        showToast(err.message, 'danger');
      } finally {
        state.isMigrating = false;
        updateSelectedMigrateCount();
      }
    });

    // 安全演示与设置事件
    document.getElementById('btnSimulateAttack').addEventListener('click', async () => {
      try {
        const res = await rpc('runSecuritySelfTest', { mode: 'simulatedMz' });
        applySnapshot(res);
        showToast(`🛡️ 防毒自测拦截成功：${res.reason}`, 'danger', 5500);
      } catch (err) {
        showToast(err.message, 'danger');
      }
    });

    document.getElementById('btnTestRealFile').addEventListener('click', async () => {
      try {
        const res = await rpc('runSecuritySelfTest', { mode: 'pickFile' });
        if (res?.cancelled) return;
        applySnapshot(res);
        if (res.isValid) showToast(`该文件通过了魔数校验：${res.reason}`, 'ok');
        else showToast(`🛡️ 已拦截危险文件：${res.reason}`, 'danger', 5500);
      } catch (err) {
        showToast(err.message, 'danger');
      }
    });

    document.getElementById('settingTheme').addEventListener('change', async (e) => {
      const res = await rpc('updateSettings', { theme: e.target.value });
      applySnapshot(res);
      showToast(e.target.value === 'emeraldObsidian' ? '已切换为「深曜翡翠」经典主题' : '已切换为「彩虹星猫」主题 ✦');
    });
    document.getElementById('settingPauseRule').addEventListener('change', async (e) => {
      const res = await rpc('updateSettings', { pauseRule: e.target.value });
      applySnapshot(res);
    });
    document.getElementById('settingMonitor').addEventListener('change', async (e) => {
      const res = await rpc('updateSettings', { targetMonitorDeviceName: e.target.value });
      applySnapshot(res);
    });
    document.getElementById('settingScaleMode').addEventListener('change', async (e) => {
      const res = await rpc('updatePlayback', { scaleMode: e.target.value });
      applySnapshot(res);
    });
    document.getElementById('settingPlaybackRate').addEventListener('change', async (e) => {
      const res = await rpc('updatePlayback', { playbackRate: Number(e.target.value) });
      applySnapshot(res);
    });
    document.getElementById('settingMinimizeToTray').addEventListener('change', async (e) => {
      const res = await rpc('updateSettings', { minimizeToTrayOnClose: e.target.checked });
      applySnapshot(res);
    });
    document.getElementById('settingAutoStart').addEventListener('change', async (e) => {
      const res = await rpc('updateSettings', { autoStart: e.target.checked });
      applySnapshot(res);
      showToast(e.target.checked ? '已开启开机静默自启' : '已关闭开机自启');
    });
    document.getElementById('btnPickLibraryFolder').addEventListener('click', async () => {
      const res = await rpc('pickLibraryFolder');
      if (res?.settings) {
        applySnapshot(res);
        showToast('壁纸脱管存储目录已更新');
      }
    });
    document.getElementById('btnRestoreDesktop').addEventListener('click', async () => {
      const res = await rpc('stopWallpaper');
      applySnapshot(res);
      showToast('已停止动态壁纸并还原 Windows 桌面壁纸');
    });

    // 底部播控条
    document.getElementById('btnPlayPause').addEventListener('click', async () => {
      const res = await rpc('togglePause');
      applySnapshot(res);
    });
    document.getElementById('btnNext').addEventListener('click', async () => {
      const res = await rpc('nextWallpaper');
      applySnapshot(res);
    });
    document.getElementById('btnPrev').addEventListener('click', async () => {
      const res = await rpc('prevWallpaper');
      applySnapshot(res);
    });
    document.getElementById('btnMute').addEventListener('click', async () => {
      const muted = !(state.settings?.muted ?? true);
      const res = await rpc('updatePlayback', { muted });
      applySnapshot(res);
    });
    document.getElementById('volumeSlider').addEventListener('input', async (e) => {
      const vol = Number(e.target.value) / 100;
      const res = await rpc('updatePlayback', { volume: vol, muted: vol === 0 });
      applySnapshot(res);
    });
  }

  function escapeHtml(str) {
    return String(str || '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  async function bootstrap() {
    bindEvents();
    try {
      const initData = await rpc('init');
      applySnapshot(initData);
    } catch (err) {
      showToast('控制台初始化失败：' + err.message, 'danger');
    }
  }

  bootstrap();
})();
