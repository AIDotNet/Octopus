import { commands, config, env, git, textEditor, ui } from 'octopus';

const KEY_ENABLED = 'octopus.git-gutter.enabled';
const KEY_BASE = 'octopus.git-gutter.base';
const KEY_UNTRACKED = 'octopus.git-gutter.showUntracked';
const END_OF_LINE_COL = 1_000_000;

function isChinese() {
  return String(env.language ?? '').toLowerCase().startsWith('zh');
}

function t(zh, en) {
  return isChinese() ? zh : en;
}

function readSettings() {
  const enabled = config.get(KEY_ENABLED);
  const rawBase = String(config.get(KEY_BASE) ?? 'HEAD').toUpperCase();
  const base = rawBase === 'INDEX' ? 'INDEX' : 'HEAD';
  const showUntracked = !!config.get(KEY_UNTRACKED);
  return { enabled: enabled !== false, base, showUntracked };
}

function describeHunk(hunk) {
  if (hunk.kind === 'added') {
    const count = Math.max(1, hunk.endLine - hunk.startLine + 1);
    return t(`Git: 新增 ${count} 行（点击查看操作）`, `Git: ${count} line(s) added (click for actions)`);
  }
  if (hunk.kind === 'modified') {
    const count = Math.max(1, hunk.endLine - hunk.startLine + 1);
    const oldCount = Math.max(1, hunk.oldEndLine - hunk.oldStartLine + 1);
    return t(`Git: 修改 ${count} 行（原 ${oldCount} 行，点击预览）`, `Git: ${count} line(s) modified (was ${oldCount}, click to preview)`);
  }
  const delCount = Math.max(1, hunk.oldEndLine - hunk.oldStartLine + 1);
  return t(`Git: 此处删除了 ${delCount} 行（点击预览）`, `Git: ${delCount} line(s) deleted here (click to preview)`);
}

function buildRevertEdit(hunk, lineCount) {
  const removed = Array.isArray(hunk.removedLines) ? hunk.removedLines : [];
  if (hunk.kind === 'added') {
    if (hunk.endLine < lineCount) {
      return {
        range: { startLine: hunk.startLine, startColumn: 1, endLine: hunk.endLine + 1, endColumn: 1 },
        text: '',
      };
    }
    if (hunk.startLine > 1) {
      return {
        range: { startLine: hunk.startLine - 1, startColumn: END_OF_LINE_COL, endLine: hunk.endLine, endColumn: END_OF_LINE_COL },
        text: '',
      };
    }
    return {
      range: { startLine: 1, startColumn: 1, endLine: hunk.endLine, endColumn: END_OF_LINE_COL },
      text: '',
    };
  }

  const expectedOldCount = Math.max(0, hunk.oldEndLine - hunk.oldStartLine + 1);
  if (removed.length !== expectedOldCount) return null;

  if (hunk.kind === 'modified') {
    return {
      range: { startLine: hunk.startLine, startColumn: 1, endLine: hunk.endLine, endColumn: END_OF_LINE_COL },
      text: removed.join('\n'),
    };
  }

  if (hunk.kind === 'deleted') {
    if (hunk.startLine <= 0) {
      return {
        range: { startLine: 1, startColumn: 1, endLine: 1, endColumn: 1 },
        text: `${removed.join('\n')}\n`,
      };
    }
    return {
      range: { startLine: hunk.startLine, startColumn: END_OF_LINE_COL, endLine: hunk.startLine, endColumn: END_OF_LINE_COL },
      text: `\n${removed.join('\n')}`,
    };
  }
  return null;
}

export async function activate(ctx) {
  if (!env.hasCapability('textEditor.gutter') || !env.hasCapability('git.diffHunks')) {
    return;
  }

  const addedType = textEditor.createDecorationType({
    gutter: { position: 'afterLineNumbers', order: 10, shape: 'bar', color: 'success', width: 3, radius: 1.5, clickable: true },
    overviewRuler: { color: 'success', lane: 'left' },
  });
  const modifiedType = textEditor.createDecorationType({
    gutter: { position: 'afterLineNumbers', order: 10, shape: 'bar', color: '#3B82F6', width: 3, radius: 1.5, clickable: true },
    overviewRuler: { color: '#3B82F6', lane: 'left' },
  });
  const deletedAfterType = textEditor.createDecorationType({
    gutter: { position: 'afterLineNumbers', order: 10, shape: 'pill', placement: 'afterLine', color: 'danger', width: 3, radius: 1.5, clickable: true },
    overviewRuler: { color: 'danger', lane: 'left' },
  });
  const deletedTopType = textEditor.createDecorationType({
    gutter: { position: 'afterLineNumbers', order: 10, shape: 'pill', placement: 'beforeLine', color: 'danger', width: 3, radius: 1.5, clickable: true },
    overviewRuler: { color: 'danger', lane: 'left' },
  });
  ctx.subscriptions.push(addedType, modifiedType, deletedAfterType, deletedTopType);

  /** @type {Map<string, { id: string, path: string, version: number, lineCount: number, isRemote: boolean, hasRemoteGit?: boolean, isReadOnly: boolean }>} */
  const editors = new Map();
  /** @type {Map<string, number>} */
  const refreshSeq = new Map();
  /** @type {Map<string, { entryId: string, handle: { dispose(): void } }>} */
  const openZones = new Map();

  function closeZone(editorId) {
    const existing = openZones.get(editorId);
    if (!existing) return;
    openZones.delete(editorId);
    try { existing.handle.dispose(); } catch {}
  }

  async function refreshEditor(info) {
    if (!info || !info.id || !info.path) return;
    if (info.isRemote && !info.hasRemoteGit) {
      textEditor.clearDecorations(info.id);
      return;
    }

    const settings = readSettings();
    if (!settings.enabled) {
      textEditor.clearDecorations(info.id);
      closeZone(info.id);
      return;
    }

    const seq = (refreshSeq.get(info.id) ?? 0) + 1;
    refreshSeq.set(info.id, seq);

    let result;
    try {
      result = await git.diffHunks(info.path, {
        base: settings.base,
        editorId: info.id,
        includeRemovedLines: true,
      });
    } catch {
      if (refreshSeq.get(info.id) === seq) textEditor.clearDecorations(info.id);
      return;
    }

    // Drop stale async diff results when a newer edit has already arrived.
    if (refreshSeq.get(info.id) !== seq || !editors.has(info.id)) return;

    if (!result || result.isBinary || (!result.tracked && !settings.showUntracked)) {
      textEditor.clearDecorations(info.id);
      return;
    }

    const added = [];
    const modified = [];
    const deletedAfter = [];
    const deletedTop = [];

    for (const hunk of result.hunks ?? []) {
      const entryId = `${hunk.kind}:${hunk.startLine}-${hunk.endLine}:${hunk.oldStartLine}-${hunk.oldEndLine}`;
      const entry = {
        id: entryId,
        startLine: Math.max(1, hunk.startLine),
        endLine: Math.max(1, hunk.endLine),
        hoverText: describeHunk(hunk),
        data: { hunk, base: settings.base, version: result.version ?? info.version },
      };

      if (hunk.kind === 'added') {
        added.push(entry);
      } else if (hunk.kind === 'modified') {
        modified.push(entry);
      } else if (hunk.startLine <= 0) {
        deletedTop.push(entry);
      } else {
        deletedAfter.push(entry);
      }
    }

    textEditor.setDecorations(info.id, addedType, added);
    textEditor.setDecorations(info.id, modifiedType, modified);
    textEditor.setDecorations(info.id, deletedAfterType, deletedAfter);
    textEditor.setDecorations(info.id, deletedTopType, deletedTop);
  }

  async function refreshAllEditors() {
    for (const info of editors.values()) {
      await refreshEditor(info);
    }
  }

  for (const info of await textEditor.list()) {
    editors.set(info.id, info);
    await refreshEditor(info);
  }

  ctx.subscriptions.push(
    textEditor.onDidOpen(info => {
      editors.set(info.id, info);
      refreshEditor(info);
    }),
    textEditor.onDidClose(e => {
      editors.delete(e.editorId);
      refreshSeq.delete(e.editorId);
      closeZone(e.editorId);
    }),
    textEditor.onDidChangeContent(e => {
      const prev = editors.get(e.editorId);
      const updated = {
        id: e.editorId,
        path: e.path,
        version: e.version,
        lineCount: e.lineCount,
        isRemote: prev?.isRemote ?? false,
        hasRemoteGit: prev?.hasRemoteGit ?? false,
        isReadOnly: prev?.isReadOnly ?? false,
      };
      editors.set(e.editorId, updated);
      closeZone(e.editorId);
      refreshEditor(updated);
    }),
    textEditor.onDidSave(e => {
      const prev = editors.get(e.editorId);
      if (!prev) return;
      prev.version = e.version;
      refreshEditor(prev);
    }),
    git.onDidChange(() => {
      refreshAllEditors();
    }),
    config.onDidChange(() => {
      refreshAllEditors();
    }),
    textEditor.onDidClickGutter(e => {
      const currentZone = openZones.get(e.editorId);
      if (currentZone && currentZone.entryId === e.entryId) {
        closeZone(e.editorId);
        return;
      }
      closeZone(e.editorId);

      const meta = editors.get(e.editorId);
      const payload = e.data;
      const hunk = payload?.hunk;
      if (!meta || !hunk) return;

      const removed = Array.isArray(hunk.removedLines) ? hunk.removedLines : [];
      const revertEdit = !meta.isReadOnly ? buildRevertEdit(hunk, meta.lineCount) : null;
      const anchorLine = hunk.kind === 'deleted' ? Math.max(0, hunk.startLine) : Math.max(1, hunk.endLine);
      const previewLines = Math.min(8, removed.length);
      const heightInLines = Math.max(3, Math.min(12, previewLines + 3));
      const baseLabel = payload?.base ?? 'HEAD';

      const handle = textEditor.setViewZone(e.editorId, {
        id: 'git-hunk-preview',
        afterLine: anchorLine,
        heightInLines,
        render() {
          const actions = [];
          if (revertEdit) {
            actions.push(ui.button({
              label: t('撤销此块', 'Revert Hunk'),
              size: 'sm',
              variant: 'secondary',
              onClick: async () => {
                const res = await textEditor.applyEdits(e.editorId, [revertEdit], {
                  expectedVersion: payload?.version,
                  undoStop: true,
                });
                closeZone(e.editorId);
                if (!res?.applied) {
                  ui.toast(t('编辑器内容已变化，请重试撤销。', 'Editor changed; please retry revert.'), { kind: 'warning' });
                }
              },
            }));
          }
          if (env.hasCapability('git.stageHunkCommand')) {
            actions.push(ui.button({
              label: t('暂存此块', 'Stage Hunk'),
              size: 'sm',
              variant: 'primary',
              onClick: async () => {
                const res = await commands.execute('octopus.git.stageHunk', {
                  path: meta.path,
                  startLine: hunk.startLine,
                  endLine: hunk.endLine,
                  editorId: e.editorId,
                });
                closeZone(e.editorId);
                if (res?.staged) {
                  ui.toast(t('已暂存该变更块', 'Staged hunk'), { kind: 'success', durationMs: 2000 });
                } else if (res?.reason === 'unsavedChanges') {
                  ui.toast(t('请先保存文件后再暂存变更块。', 'Save the file before staging a hunk.'), { kind: 'warning' });
                } else {
                  ui.toast(t('暂存变更块失败。', `Failed to stage hunk (${res?.reason ?? 'error'}).`), { kind: 'danger' });
                }
              },
            }));
          }
          actions.push(ui.button({
            label: t('关闭', 'Close'),
            size: 'sm',
            variant: 'ghost',
            onClick: () => closeZone(e.editorId),
          }));

          const body = [
            ui.row({ justify: 'between', align: 'center', gap: 8 }, [
              ui.text(t(`原内容 (${baseLabel})`, `Original (${baseLabel})`), { variant: 'caption' }),
              ui.row({ gap: 6 }, actions),
            ]),
          ];
          if (removed.length > 0) {
            body.push(ui.code(removed.join('\n')));
          } else {
            body.push(ui.text(t('纯新增代码块（基准版本中无对应行）。', 'Newly added lines (not present in base revision).'), { variant: 'caption' }));
          }
          return ui.card({}, body);
        },
      });
      openZones.set(e.editorId, { entryId: e.entryId ?? '', handle });
    }),
  );
}

export function deactivate() {}
