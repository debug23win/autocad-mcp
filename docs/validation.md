# Validation

This describes current validation procedures. Release-specific evidence is in [CHANGELOG.md](../CHANGELOG.md).

## Automated tests

Run `scripts/build.ps1`, then `scripts/test.ps1` (or `dotnet test tests/CadMcp.Tests`). xUnit tests in `tests/CadMcp.Tests` cover:

- named-pipe framing, broker startup, graceful shutdown, and stale-version replacement;
- operation journals, lost-response recovery without duplicate writes, large-result archives, cancellation isolation;
- edit/acceptance parsing, geometry checks, image calibration, AutoLISP wrappers;
- chat history/attachments, Markdown, Word export;
- bounded DOCX text extraction, stable attachment snapshots, read-error diagnostics and Unicode-safe result paging;
- complete multi-column table page traversal, actual MCP schema/large counts, and standard-review pair coverage/budget reporting for 470/500 entities;
- Codex/Claude protocols with fake processes in `tests/CadMcp.TestCli`: streaming, follow-ups, cancellation, model selection, refusal of interactive requests, command-line length;
- explicit OpenAI/Anthropic API authentication with synthetic keys: official routing, session isolation, redaction and non-persistence;
- Perplexity HTTP/SSE and local MCP execution: continuation, tool schemas, sources, token accounting, cancellation and incomplete responses;
- Qwen/Kimi ACP fixtures: subscription-only model selection, session restoration, exact CAD permissions, denied shell/filesystem RPCs and operation IDs for durable duplicate suppression;
- Qwen/Kimi executable discovery, native/standalone/npm layouts, bounded launcher resolution, argument preservation and fixed official installer commands without executing installers;
- real MCP SDK over built `CadMcp.Host` stdio: tool listing/read-only annotations, drawing pinning, assistant restrictions.

These tests do not run AutoCAD, real CLIs, or models. Tests run serially because they launch processes/brokers and measure time.

## DWG safety after transaction-policy changes

Automated tests cover retaining completed receipts after journal-write failure/cache eviction and rejecting mixed batches with out-of-transaction actions. They do not prove native rollback.

On Windows with installed AutoCAD, use a separate test DWG only:

1. Submit ordinary geometry with an impossible enforced criterion. Verify created entities are absent after failure and after reopening.
2. Submit `layout_create` plus `line` in both orders. Both must return `SINGLE_OPERATION_REQUIRED` without creating either object.
3. Run `layout_create` alone. Verify `checkpoint.path` exists/opens, SHA-256 matches the receipt, and the new layout is absent from the checkpoint. Open it separately.
4. Apply an impossible enforced criterion to an out-of-transaction action. Require `partial_changes_possible` and checkpoint path; inspect actual DWG state without automatic replay.
5. In an isolated profile, deny writes to recovery. A new out-of-transaction action must return `CHECKPOINT_FAILED` before modifying the DWG. Restore access afterward.
6. Check Undo/Redo and reopening after a successful ordinary batch. Finish Undo, leave chat open at least 10 seconds for background context/document polls, then Redo must restore the whole batch. Compare with chat closed. `CADMCPGUISTABILITY` explicitly polls `cad_context`, `cad_catalog`, `cad_snapshot`, and documents between separate Undo/Redo commands, including linked tables. Repeat on installed AutoCAD 2027 and Civil/Map: base AutoCAD 2025 does not establish their behavior.

`ForRead` does not require document locking. [Autodesk lockDocument documentation](https://help.autodesk.com/cloudhelp/2026/ENU/OARX-RefGuide/files/OARX-RefGuide-AcApDocManager__lockDocument_AcApDocument__AcAp__DocLockMode_ACHAR__ACHAR__bool.html) notes that locking counts as starting a command. Ordinary reads therefore run on the CAD thread without write locks; edits and `cad_edit_preview` retain them. This correction requires live Redo validation; compilation/unit tests are insufficient.

## CI

`.github/workflows/ci.yml` runs on Windows for pull requests and `main`:

1. Installs .NET 8/10 and checksum-verified AutoCAD 2025 reference assemblies from NuGet (`scripts/autocad-references.ps1`). References are excluded from payloads/installers.
2. Restores packages in locked mode.
3. Builds every `.github/ci-projects.txt` project, including .NET 10 adapters/native probes, with warnings as errors.
4. Runs tests and retains TRX results.
5. Runs the native WPF theme probe, including saved provider/model settings, API key controls for Codex/Claude/Perplexity, and subscription/setup controls for Qwen/Kimi, including disabled installation/discovery during an active operation. This exercises the UI without running installers, authenticated model requests or AutoCAD geometry changes.

## Releases

`.github/workflows/release.yml` builds Windows installers through `scripts/build-installer.ps1`:

1. Repeats CI checks on the release commit.
2. Publishes the framework-dependent x64 host and client and checks for unwanted embedded runtimes.
3. Compiles with Inno Setup 6.3 or newer.
4. Verifies every payload file against its manifest.
5. Writes `validation.json` and `SHA256SUMS.txt`.

PRs changing release tooling/version only build an installer artifact. Public publishing is manually dispatched on `main` (Actions → Release → Run workflow) with the `Directory.Build.props` version, creating pre-release `v<version>`. Notes come from that version's CHANGELOG section. Workflows do not run AutoCAD checks; their results are added to CHANGELOG manually.

## AutoCAD probes

Run manually on a machine with AutoCAD, without working drawings:

- `tests/CadMcp.CoreProbe` / `scripts/test-autocad-core.ps1`: Core Console; `scripts/test-dwg-read.ps1`: DWG reading.
- `tests/CadMcp.NativeProbe` / `scripts/test-autocad-gui.ps1`: AutoCAD/Map GUI (`-Product MAP`).
- `tests/CadMcp.GuiProbe`: multiple-DWG/layout-reading commands, loaded through NETLOAD.
- `tests/CadMcp.ChatPanelProbe`: standalone WPF panel.
- [Live checklist](live-checklist.md).

For 0.11.1 translation/replacement regressions, build `tests/CadMcp.CoreProbe`, then:

```powershell
./scripts/test-autocad-core.ps1 -TextRegressionOnly -DynamicTextFixture 'C:\Program Files\Autodesk\AutoCAD 2025\Sample\ru-RU\Dynamic Blocks\Annotation - Metric.dwg'
```

This starts a separate hidden Core Console with temporary profile/DWG. The standard sample is read-only and cloned into the fixture. Other locales require the corresponding local dynamic-block sample. Missing samples mean unperformed validation, not success. Checks/errors are saved to the probe's `result.json`; success is copied to `artifacts/core-probe-latest.json`.

For 0.11.2 crashes, build `tests/CadMcp.NativeProbe`; installed AutoCAD 2025/2026 is required:

```powershell
./scripts/test-autocad-gui.ps1 -Command CADMCPSHEETREGEN -TimeoutSeconds 1200
```

The probe recreates A1 batches in fresh drawings: frame, table, cross-table formula, notes, combined, after preview, `render_then_edit`, and `frame_explode`. Each step is recorded to `.progress` before execution. `-Variants` selects variants; `-Plan` replays an operation-receipt plan. Results: `artifacts/gui-probe-latest.json`.

## Real CLI probes

Optional subscription-backed probes use a recording CAD fixture and do not modify drawings. After a Release build, run from the repository root:

- `CadMcp.TestCli.exe --live-subagent-test codex|claude <cli>`: read-only assistant;
- `CadMcp.TestCli.exe --live-codex-model-test <cli> [--resume-conversation <id>]`: model selection/conversation continuity;
- `CadMcp.TestCli.exe --live-codex-approval-test <cli>`: Codex CAD permissions;
- `CadMcp.TestCli.exe --cli-config-check <cli>`: MCP/assistant-role configuration acceptance.

## Agent evaluation

`benchmarks/` grades actual post-run DWG state using hidden checks, hard failures (false success, unrequested deletion, out-of-scope edits, fabricated tools, unsupported writes, replay of unknown edits, bypassing Lisp denial), three runs per task, empty-run grader validation, and comparison against the previous release. See [benchmarks/README.md](../benchmarks/README.md); commands: `CadMcp.Host.exe --capture-evidence`, `--grade`, `--grade-selfcheck`.

## Review safety regression suite

Managed/MCP tests in `ReviewRegressionTests`, `ProviderWatchdogTests`, and `ReferenceDownloadTests` cover ambiguous transport recovery, historical save provenance, C# replay before compilation, incomplete verification targets, streaming snapshot budgets, table component selection, Map acceptance rejection before worker calls, checkpoint file evidence, silent Claude processes and stalled download bodies.

On Windows with installed AutoCAD, build `tests/CadMcp.CoreProbe` and run a separate owned Core Console fixture:

```powershell
./scripts/test-autocad-core.ps1 -ReviewSafetyOnly
```

`CADMCPREVIEWSAFETY` refuses interactive AutoCAD and nonempty/out-of-directory drawings. It checks a 3000-vertex mesh's pages, manual removal of a linked table source followed by an unrelated edit, rejection of affected broken dependencies, explicit repair, incomplete C# verification targets, and survival/hash of the first of eleven recovery copies. Success removes only the copies created by this fixture; failures retain their paths in `result.json`. Compile success does not mean the probe ran.

Run GUI Undo/Redo probes separately, including an open idle MCP chat; Core Console does not validate GUI command history. Test each supported installed product/runtime: AutoCAD 2025 .NET 8, updated 2025/2026 .NET 10, 2027, and available Civil/Map variants. Include a controlled post-commit disconnect and reopen checks. Record exact product/update and skipped prerequisites; a missing product is unperformed coverage.

`ConservativeReviewFixTests` exercises actual stdio MCP Host diagnostics, compact archived C# status with persisted replay identity, untouched valid xref-stream PDFs, rejected invalid PDFs, and unchanged/repairable classic PDFs. PDF normalization is linked directly from its production source into the managed test project. Queue admission now uses the same gate for reads and writes, preserving durable journal acceptance before enqueue; installed-AutoCAD concurrency remains a native check. Added disposal of temporary native collections requires the existing geometry probes in installed products.

## Isolated C# and guarded replacement

With Allow C# off, cad_csharp must fail with CSHARP_DISABLED before reference
loading/submission; historical receipts remain readable. With it on, verify a
different acad.exe PID, one script invocation, clean child exit, saved output
readback/hash and replacement of the same logical document/project. Verify both
a saved DWG and an unsaved drawing, a retained pre-operation checkpoint and
old disk backup. The reopened drawing has a new native database and Undo history.

Force a crash, a startup dialog/timeout and cancellation in the child. The primary
AutoCAD and a second unrelated AutoCAD must remain running, the original must
not be replaced, the receipt must expose exit/PID/last phase, and no replay occurs.
Modify the original, change its filename/disk file, revoke/re-enable permission
or keep a CAD command active while the child runs: replacement must refuse and
retain output. Force reopening/rollback errors and verify manual-recovery evidence.

Use CADMCPFEATUREPROBE for attributed-block explode preview: attribute text must
read back, the original reference must survive rollback and the tracked revision
must remain stable under the read scope. DBMOD may still change and is disclosed.
Verify OneDrive consumer/business/custom roots and junction aliases are refused
for workspaces and mutable outputs while reference reads remain available.

Managed CI does not establish that these live AutoCAD scenarios passed.
