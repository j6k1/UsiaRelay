# AGENTS.md — UsiaRelay

設計の唯一の権威は `spec.md`（USI 将棋エンジン遠隔対局、v4.3.6 / wire ver=5）。既存コードを「踏襲すべきパターン」として扱わないこと。実装前に該当セクションを読むこと。

## 実行環境: .NET 10 LTS（移行済み・検証済み）
- インストール済み SDK: 8.0.204 / 10.0.405。`global.json` は `"10.0.0"` + `rollForward: latestMinor` にピン留め済みで、新規プロジェクトは `net10.0` をターゲットにする。
- spec 冒頭方針「API レベルは .NET 8 互換」: net9/10 専用の新 API を意図的に使う場合は spec と突き合わせてから。**実測済みの罠**: .NET 10 の `Console.In.ReadLineAsync(ct)` はリダイレクト済み stdin で同期的にブロックする（UsiProxy は Task.Run で回避、spec §14）。

## 現状（2026-12-27 時点で実装完了・検証済み）
- spec §15 の 4 プロジェクトすべて実装済み: `Usia.Shared`（Wire/Aead/JsonWire/StreamClassifier/ChannelParams/ConfigModels/SecureSession）+ `Usia.Relay` / `Usia.RemoteAgent` / `Usia.Proxy`（各 exe、AssemblyName は UsiRelay/UsiRemoteAgent/UsiProxy）。
- `Usia.Tests`: 25 件すべて緑（3 連続実行で安定）。テストベクトルは `Usia.Tests/vectors.json` にコミット済み。再生成は `$env:USIA_GEN_VECTORS='1'` で `Vectors_Regenerate` を実行してから通常テストで一致検証。
- e2e スモーク（リポジトリ外 `C:\Users\jinpu\AppData\Local\Temp\opencode\usia-e2e\`、FakeEngine 同梱）3 フェーズ全パス: A=ハッピーパス / B=NO_CAPACITY 拒否(exit 1) / C=Relay 再起動→CTL 再宣告のみで透過復旧。
- 未着手: リント・フォーマット設定なし。Linux 実機での RemoteAgent 検証（コード上は Win32 非依存を維持）。

## ビルドコマンド
- リポジトリルートで `dotnet build`（`.slnx` は SDK 9+ で解釈可能。10.0.405 で成功を確認済み）。
- **注意**: ビルド成否は必ず終了コードで確認すること。`dotnet build -v q | Select-Object -Last 2` はエラー行を切り落として stale バイナリのテストをやる原因になった（実事故り）。

## 環境の落とし穴（日本語 Windows / CP932）
- シェル出力で日本語ドキュメントが文字化けするが、ファイル自体は正常な UTF-8（spec.md は BOM なし）。読む前に `[Console]::OutputEncoding=[Text.Encoding]::UTF8`。壊れていると誤解して再エンコードしないこと。
- `git` がこのシェルの PATH にない。`opencode.jsonc` が git の変更系コマンドを deny（status/diff/log/rev-parse のみ許可）→ コミットを試みない。shell/edit は都度承認プロンプトが出る前提。
- USI エンジンの stdio は明示的に UTF8 へ切り替える（既定の CP932 で出力が化ける。spec §14）。

## 設計上のレッドライン（v4.3.1。実装中にうっかり破りやすい）
- 状態永続化は全面撤廃済み: journal・コマンド replay・gameId・RESUME/SUSPENDED を追加しない。異常時は常にまっさら起動（§2・変更履歴 v4.2）。
- Relay(VPS) はバイト転送のみ: 復号しない、鍵を持たない、平文をログに出さない。再起動は CTL_ENGINE_ID 再宣告で透過（§11）。
- 共通鍵 K を直接 AES-GCM に使わない（HKDF の ikm のみ、§4）。**AES-GCM ノンスは byte[0] に streamTag(flags&1) が必須**——ストリーム間同一 seq で同一鍵・同一ノンス衝突になる（§7）。ヘッダ=固定 28B+agentId(UTF-8 ≤128B) の可変長で wire ver=5。タグ検証失敗は close(1002) で再試行しない（§5–8）。
- **ring は全 RELIABLE フレーム（ACK/PING/PONG/CH_CLOSE 含む）を保持**。「同種差し替え式」に戻すと go-back-N に永久空洞が残る（§9.2・v4.3.1）。parking 中は周期性 ACK の生成も止める（§9.3）。
- **エージェントは GUI と無関係に usi/isready を送らない**（v4.3.5 §6/§14）: HS はプロセス生存確認のみで ok、確立後は純パススルーで**内容変換ゼロ**。exactly-once フィルタは `option` 消失退歩を起こし撤去済み（重複ブロックは GUI が usi を複数回送った場合のみ＝direct-launch と同一挙動）。`id`/`option`/`usiok` は RELIABLE（§9.1）。エンジン無応答は HS 拒否でなく確立後 wdog（コメント行+CH_CLOSE{ENGINE_NO_USIOK/ENGINE_NO_READYOK}）で告げる。内部 probe を復活させると一度きり応答のエンジン（tiger）が壊れる
- **エンジン stdin への書き込みは単一ポンプ直列化 MUST**（v4.3.6 §14）: フレーム到着ごとに `StreamWriter.WriteAsync` を fire-and-forget で多重起動しない。StreamWriter はスレッドセーフでなく、burst（確立時 flush・将棋所の setoption→position→go 連打）で**例外なく行が黙って消える**（実事故り: `go` がエンジンに届かず「engine lines since go = 0」）。受信経路はチャネルに積むだけ、専任ポンプが行単位 write+flush を不可分に直列実行し、quit も含む全書き込みを同一ポンプ経由にする
- UsiRemoteAgent は Linux でも動くこと。DPAPI / ProtectedData など Win32 固有 API を共有コードに入れない（鍵保護は OS ファイル権限、§4・§15）。
