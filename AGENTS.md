# AGENTS.md — UsiaRelay

設計の唯一の権威は `spec.md`（USI 将棋エンジン遠隔対局、v4.3）。既存コードを「踏襲すべきパターン」として扱わないこと。実装前に該当セクションを読むこと。

## 実行環境: .NET 10 LTS（移行済み・検証済み）
- インストール済み SDK: 8.0.204 / 10.0.405。`global.json` は `"10.0.0"` + `rollForward: latestMinor` にピン留め済みで、新規プロジェクトは `net10.0` をターゲットにする。
- spec 冒頭方針「API レベルは .NET 8 互換」: net9/10 専用の新 API を意図的に使う場合は spec と突き合わせてから。

## 現状（着工時に再確認）
- `UsiaRelay/Program.cs` は console テンプレートの "Hello World" のみ、依存パッケージなし。実装未着手。
- 計画構成は spec §15: `Usia.Shared` / `Usia.Relay` / `Usia.RemoteAgent` / `Usia.Proxy`（いずれも未作成）。
- テストプロジェクト未作成。必須テスト項目は spec §16（暗号テストベクトルを Shared に置く）。リント・フォーマット設定なし。

## ビルドコマンド
- リポジトリルートで `dotnet build`（`.slnx` は SDK 9+ で解釈可能。10.0.405 で成功を確認済み）。

## 環境の落とし穴（日本語 Windows / CP932）
- シェル出力で日本語ドキュメントが文字化けするが、ファイル自体は正常な UTF-8（spec.md は BOM なし）。読む前に `[Console]::OutputEncoding=[Text.Encoding]::UTF8`。壊れていると誤解して再エンコードしないこと。
- `git` がこのシェルの PATH にない。`opencode.jsonc` が git の変更系コマンドを deny（status/diff/log/rev-parse のみ許可）→ コミットを試みない。shell/edit は都度承認プロンプトが出る前提。
- USI エンジンの stdio は明示的に UTF8 へ切り替える（既定の CP932 で出力が化ける。spec §14）。

## 設計上のレッドライン（v4.3。実装中にうっかり破りやすい）
- 状態永続化は全面撤廃済み: journal・コマンド replay・gameId・RESUME/SUSPENDED を追加しない。異常時は常にまっさら起動（§2・変更履歴 v4.2）。
- Relay(VPS) はバイト転送のみ: 復号しない、鍵を持たない、平文をログに出さない。再起動は CTL_ENGINE_ID 再宣告で透過（§11）。
- 共通鍵 K を直接 AES-GCM に使わない（HKDF の ikm のみ、§4）。**AES-GCM ノンスは byte[0] に streamTag(flags&1) が必須**——ストリーム間同一 seq で同一鍵・同一ノンス衝突になる（§7）。ヘッダ=固定 28B+agentId(UTF-8 ≤128B) の可変長で wire ver=5。タグ検証失敗は close(1002) で再試行しない（§5–8）。
- UsiRemoteAgent は Linux でも動くこと。DPAPI / ProtectedData など Win32 固有 API を共有コードに入れない（鍵保護は OS ファイル権限、§4・§15）。
