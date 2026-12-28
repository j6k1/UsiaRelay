# UsiaRelay — USI 将棋エンジン遠隔対局システム

自宅 PC の将棋エンジン(USI)を、VPS 上のリレー経由で外部 PC の GUI から使う仕組みです。
通信は **アプリ層 AES-GCM で暗号化された WebSocket** で、中間の VPS は鍵を持たずバイト転送だけを行います。

- 設計の唯一の権威: [`spec.md`](spec.md)(v4.3.5 / wire ver=5)
- 開発エージェント向けメモ: `AGENTS.md`

```
[外部 PC]                        [VPS]                  [自宅 PC]                 [エンジン]
GUI ──stdio── UsiProxy ══ws══ UsiRelay ══ws══ UsiRemoteAgent ──stdio── USI エンジン
              (暗号化端点)      (中継のみ・無鍵)   (暗号化端点・エンジン管理)
```

## リポジトリ構成

| プロジェクト | 成果物(exe 名) | 役割 | デプロイ先 |
|---|---|---|---|
| `Usia.Shared` | (クラスライブラリ) | ワイヤフォーマット / AEAD / 2 系統ストリーム+ACK+ring / 状態機械 | — |
| `Usia.Relay` | `UsiRelay` | バイト中継のみ。復号しない・鍵を持たない・平文をログに出さない | VPS (Ubuntu) |
| `Usia.RemoteAgent` | `UsiRemoteAgent` | USI エンジンの起動/管理、WS 自動再接続 | 自宅 PC (Windows/Linux) |
| `Usia.Proxy` | `UsiProxy` | GUI 用 stdio façade。GUI からは「USI エンジンプロセス」に見える | 外部 PC (原則 Windows) |

## ビルド

### 必要条件

- **.NET 10 SDK**(リポジトリルートの `global.json` が `"10.0.0"` + `rollForward: latestMinor` にピン留め済み。検証済み SDK: 10.0.405)
- サードパーティ NuGet 依存はゼロ(標準ライブラリのみ)

### ビルドとテスト

```powershell
# リポジトリルートで(slnx は SDK 9+ で解釈可能)
dotnet build

# ユニットテスト(spec §16。暗号テストベクトル vectors.json との一致検証を含む)
dotnet test Usia.Tests/Usia.Tests.csproj
```

### 配置用ビルド(publish)

リポジトリルートで実行。`--self-contained` の 2 つ(Proxy / RemoteAgent)は**ターゲットマシンに .NET ランタイム不要**。Relay のみ framework-dependent(.NET 10 **ASP.NET Core Runtime** が必要)。

```bash
# VPS (Ubuntu x64) 用のリレー。ランタイムインストール必須: apt-get install aspnetcore-runtime-10.0
dotnet publish Usia.Relay        -c Release -r linux-x64 --self-contained false -o publish/relay

# 自宅 PC 用エージェント(Windows の場合。Linux は -r linux-x64)
dotnet publish Usia.RemoteAgent  -c Release -r win-x64   --self-contained -p:PublishSingleFile=true -o publish/agent-win

# 外部 PC(GUI 側)用プロキシ
dotnet publish Usia.Proxy        -c Release -r win-x64   --self-contained -p:PublishSingleFile=true -o publish/proxy
```

`-p:PublishSingleFile=true` により RemoteAgent / Proxy は**自己完結型の単一 exe**(`UsiRemoteAgent.exe` / `UsiProxy.exe`・各約 70MB)になる——デプロイは「exe 1 個 + JSON 設定」のコピーだけでよい(同梱の `.pdb` は任意)。Relay はマルチファイル配置のまま。

## 事前準備: 共通鍵と agentId の作成

`UsiProxy` と `UsiRemoteAgent` で**同一の** `keyB64`(32 バイト)と `agentId` を共有します。**VPS には鍵を配りません**(relay.json に鍵フィールドは無し)。

```powershell
# Windows PowerShell(.NET)で 32 バイト乱数を base64 に
$b = New-Object byte[] 32
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
[Convert]::ToBase64String($b)
```

```bash
# Linux/macOS の場合
openssl rand -base64 32
```

`agentId` はこのエージェントを識別する文字列(UTF-8 で 1〜128 バイト)。Proxy 側設定と完全一致が必要。例: `home-shogi-01`。

> **注意**: 鍵ファイルは OS のファイル権限で保護してください(Linux では `chmod 600 remoteagent.json`)。紛失時は両端の設定を差し替げて再発行します。

## デプロイ

### 1. UsiRelay(VPS / Ubuntu)

```bash
sudo mkdir -p /opt/usia && sudo cp -r publish/relay/* /opt/usia/
# 設定ファイルは省略可(全既定値)。置く場合は exe と同じ場所に relay.json
sudo ufw allow 8710/tcp     # またはクラウドのセキュリティグループで 8710/tcp を開通
```

systemd で運用する(`Restart=always`。§12 の手動起動原則で**本番リレーのみ systemd 推奨**):

```ini
# /etc/systemd/system/usirelay.service
[Unit]
Description=UsiRelay (USI byte relay)
After=network-online.target

[Service]
WorkingDirectory=/opt/usia
ExecStart=/usr/bin/dotnet /opt/usia/UsiRelay.dll
Restart=always
RestartSec=3
User=nobody

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl enable --now usirelay
journalctl -u usirelay -f    # "UsiRelay listening on http://0.0.0.0:8710" が出れば起動成功
```

リレーのログには agentId / sessionId / フレーム種別 / バイト数**しか出ません**(平文・鍵は仕様上絶対に現れない)。

### 2. UsiRemoteAgent(自宅 PC)

任意のディレクトリに展開し、`remoteagent.json` を exe と同じ場所に置くか、起動引数でパスを渡す。
エンジンの実行ファイルパス(`engines[].path`)は**絶対パスで書く**(相対パスだと起動自体が失敗するか、PATH 経由で見つかった場合にカレントディレクトリが不正になる)。エージェントはエンジンプロセスを起動するとき、その exe のあるフォルダを子プロセスのカレントディレクトリとして自動的に設定する(`WorkingDirectory` のため、他エンジンを同時実行しても競合しない)。これにより評価関数ファイル等の相対パス解決は正しく動く。実際に設定された cwd はエージェントログの `engine started pid=... cwd=...` 行で確認できる。

**手動起動**(基本方針):

```powershell
.\UsiRemoteAgent.exe            # 設定は exe 隣 / cwd の remoteagent.json を自動探索
# または .\UsiRemoteAgent.exe C:\usia\remoteagent.json
```

任意で watchdog バッチ(リポジトリ同梱の [`scripts/agent-watch.bat`](scripts/agent-watch.bat) を使う)。**クラッシュ=exit 1 は 3 秒後に再起動、正常終了=exit 0 と設定エラー=exit 2 は停止**という終了コード制御になっている。

使い方: `agent-watch.bat` を `UsiRemoteAgent.exe`(と `remoteagent.json`)と同じディレクトリに置いて**ダブルクリック起動**(このバッチ経由で exe が立ち上がる形)。ログオン時に自動開始したい場合はタスク スケジューラの「ログオン時」トリガーでこの bat を登録する。watchdog なしの直接起動でも動作は同じ(クラッシュ時に再起動されないだけ)。

```
配置例:
C:\usia\agent\UsiRemoteAgent.exe
C:\usia\agent\remoteagent.json
C:\usia\agent\agent-watch.bat     ← 終了コードの履歴は watchdog.log に追記される
```

**停止方法**: そのウィンドウで **Ctrl+C** → UsiRemoteAgent が graceful にエンジン回収後に終了し(exit 0)、「Terminate batch job (Y/N)?」と聞かれるので **Y**。exit 0 は watchdog 側でも「意図的な停止」として扱われるため、うっかり N を押してもループには戻らない。ウィンドウの × ボタンでも即停止できる(設計上クリーンスタートなので安全だが、エンジンは stdin EOF 検知任せになるため Ctrl+C を推奨)。

> **やってはいけないこと**: タスクマネージャー等で `UsiRemoteAgent.exe` だけ kill すると、watchdog がクラッシュ(exit 1)とみなして再起動してしまう。停止は必ず上の手順で行うこと。

`connected to ws://...` がログ(stderr)に出れば VPS に接続済み。エンジンは**GUI から要求が来たときだけ起動する**(起動時点ではエンジン 0 個。まっさら起動が仕様)。

### 3. UsiProxy(外部 PC / GUI を使う PC)

任意のディレクトリに展開し `guiproxy.json` を exe と同じ場所に置く。
GUI の「エンジン起動コマンド」に**エンジンの代わりに UsiProxy を指定**する:

```
C:\usia\proxy\UsiProxy.exe
```

(`guiproxy.json` が exe 隣に見つかる場合、引数なしでよい。明示するなら `C:\usia\proxy\UsiProxy.exe C:\usia\proxy\guiproxy.json`)

## 起動手順(運用時)

1. **VPS**: systemd で自動起動済みのはず。確認は `journalctl -u usirelay` の `listening` 行
2. **自宅 PC**: UsiRemoteAgent を起動(watchdog 経由可)。ログの `connected to ...` を確認
3. **外部 PC**: GUI で対局を開始(=UsiProxy がエンジンとして起動される)。初回コマンドでハンドシェイクが走り、確立後に `id name ...` / `usiok` が返れば成功

GUI からの接続をエージェントが待つ形になるため、**エージェントは必ず GUI より先に起動**しておくこと。
多少の前後ならリレーのキュー(GUI→エージェント方向のみ・64 フレーム)で吸収されるが、ハンドシェイクタイムアウト(15 秒)に達すると UsiProxy は終了する。HS はプロセス生涯で 1 回しか行われない(§10/§11)ため、GUI 側でエンジンを再起動(=UsiProxy を起動し直し)する必要がある。

> **補足(v4.3.5)**: エージェントは `usi`/`isready` などのコマンドを自発送信しません(純パススルー)。GUI に届くのは **GUI 自身が送ったコマンドへの応答だけ**なので、エンジンの起動出力が二重に表示されることはありません。エンジンが起動しない・応答しない場合は約 12 秒以内に `# USIAgent: engine did not respond (...)` のコメント行と理由(`ENGINE_START_FAILED` / `ENGINE_NO_USIOK` / `ENGINE_NO_READYOK`)で通知されます(spec §6/§14)。

## 設定ファイル フォーマット

JSON はキー大小文字無視・コメント(`//`)・末尾カンマ許可。**相対パスではなく絶対パスを使う**こと(working directory はプログラムごとに異なる)。

### `relay.json`(VPS)— 省略可能、全項目に既定値

```json
{
  "listenUrls": [ "http://0.0.0.0:8710" ],
  "maxPendingHandshakes": 8,
  "sessionQueueFrames": 64,
  "sessionQueueBytes": 262144
}
```

| キー | 既定値 | 説明 |
|---|---|---|
| `listenUrls` | `["http://0.0.0.0:8710"]` | リレーの listen URL。**このファイルに鍵は書かない**(仕様上リレーは無鍵) |
| `maxPendingHandshakes` | 8 | 同時 WS 接続数の上限(リレーは AEAD 成否を観測できないため接続数で強制) |
| `sessionQueueFrames` / `sessionQueueBytes` | 64 / 262144 | エージェント link 切断中のセッション別保持キュー |

> IP あたり接続レート(10/min)と全体キュー上限(8MB)は既定値固定。
> **注意**: 起動引数のファイルが存在しない場合はエラーに**ならず**既定値で起動します(タイポに注意)。

### `remoteagent.json`(自宅 PC)— 必須項目あり

```json
{
  "endpoint": "ws://vps-host.example.com:8710/relay",
  "agentId": "home-shogi-01",
  "keyB64": "<32バイトのbase64>",
  "maxEngines": 2,
  "searchWithoutPeerSec": 600,
  "engines": [
    { "id": "gyo",   "path": "C:\\shogi\\gyokibo\\gyokibo.exe" },
    { "id": "kai",   "path": "/home/user/engines/kai/kaishajo" }
  ],
  "defaultEngine": "gyo"
}
```

| キー | 必須 | 既定値 | 説明 |
|---|---|---|---|
| `endpoint` | ✓ | — | リレー URL。`ws://`(または `wss://`)で始まること |
| `agentId` | ✓ | — | UTF-8 で 1〜128 バイト。**UsiProxy と完全一致が必要** |
| `keyB64` | ✓ | — | base64 デコード後 **32 バイト**。UsiProxy と同一 |
| `engines[].id` / `engines[].path` | ✓ | — | GUI が選択するエンジン ID と、実行ファイルの絶対パス |
| `maxEngines` | — | 2 | 同時エンジン(=セッション)上限。満杯時 parking 中セッションを LRU で退避、空きがなければ NO_CAPACITY |
| `searchWithoutPeerSec` | — | 600 | peer なし(parking)で思考を継続する上限(CPU 保護)。超過は quit+破棄 |
| `defaultEngine` | — | なし | GUI が要求した ID が見つからないときのフォールバック。無しは UNKNOWN_ENGINE で拒否 |

### `guiproxy.json`(外部 PC)— 全項目必須

```json
{
  "endpoint": "ws://vps-host.example.com:8710/relay",
  "agentId": "home-shogi-01",
  "keyB64": "<32バイトのbase64>",
  "engine": "gyo"
}
```

| キー | 必須 | 説明 |
|---|---|---|
| `endpoint` / `agentId` / `keyB64` | ✓ | リモートエージェントと**同一値**(共通鍵方式) |
| `engine` | ✓ | 接続時に要求するエンジン ID(`remoteagent.json` の `engines[].id` のいずれか) |

### 設定ファイルの探索順序(UsiRemoteAgent / UsiProxy)

1. 起動引数 1 個目(指定時は**存在しなければ exit 2**)
2. exe と同じディレクトリの `remoteagent.json` / `guiproxy.json`
3. カレントディレクトリの上記ファイル
4. 見つからなければ設定エラー(exit 2)

## 終了コード

| コード | UsiRemoteAgent | UsiProxy |
|---|---|---|
| 0 | 正常終了(shutdown / Ctrl+C) | GUI の quit/EOF で flush 後正常終了 |
| 1 | クラッシュ(watchdog は再起動する) | プロトコル違反・接続拒否(NO_CAPACITY 等)=エンジンの死として扱う |
| **2** | **設定エラー(watchdog は停止)** | **設定エラー** |

UsiRelay は ASP.NET Core の標準挙動(systemd `Restart=always` で回収)。

## トラブルシューティング

| 症状 | 確認ポイント |
|---|---|
| agent が接続しない | VPS の 8710/tcp 開通、`endpoint` のホスト名/ポート、リレーの `listening` ログ |
| GUI が起動しても無応答→切断 | エージェントが起動しているか。stdout の `# UsiaProxy: ...` コメント行に理由が出る(USI は `#` 行を無視する仕様なので GUI は動かなくなる) |
| `rejected: NO_CAPACITY` | `maxEngines` に対して接続中のセッションが多い。parking 中セッションが LRU で退避されるまで待つ、または増やす |
| `UNKNOWN_ENGINE` | `guiproxy.json` の `engine` がエージェント側の `engines[].id` に存在しない |
| `rejected: ENGINE_NO_USIOK` | エンジンが `usi` 送信後 12 秒以内に **`usiok`**(USI の正式応答。チェスの `uciok` でも可)を返さなかった。エージェントログの `engine diagnosis (...)` 行にエンジン stdout/stderr がダンプされるので見る。まず手動でエンジンを実行し、`usi` と打って `usiok` が返るか(とその所要時間)を確認すること。評価関数のロードが 12 秒を超える場合は要相談 |
| `rejected: ENGINE_START_FAILED` | `engines[].path` の exe が起動できない(絶対パスか・存在するか・ウィルス対策ソフトでのブロックを確認) |
| `rejected: ENGINE_NO_READYOK` | `usiok` は返ったが後続の `isready` に応答しない。エンジン側の異常 |
| tag 検証失敗で切断(両端ログ) | `keyB64` または `agentId` の不一致を疑う。**同じ sessionId で再試行しても開けないので再接続になる**(仕様 §5–8) |
| 日本語が文字化けする | 本番不要の設定だが、シェルで読む logs は UTF-8。CP932 コンソールだと表示だけが壊れる(実ファイルは正常) |
| 設定を変えたのに動かない | watchdog が exit code 2 で停止していないか確認。ビルド済み exe が古い可能性は成否を必ず終了コードで確認する |

## セキュリティの要点(spec §1/§4 まとめ)

- 共通鍵 K(32B)を持つのは **UsiProxy と UsiRemoteAgent のみ**。VPS は平文ヘッダ(agentId / sessionId / seq / flags)だけを見て転送する
- 通信はセッションごとに HKDF で導出した別鍵の AES-256-GCM。ノンス衝突・ストリーム間衝突への防御を wire ver=5 で確定済み
- 認証の強度は計算量に依存(32B 鍵の総当たりは不可能)。リレー側のレート制限は**スキャナ対策(可用性目的)**であり鍵の補強ではない
- `ws://` は平文 WebSocket + アプリ層暗号。追加で TLS を使いたい場合は `wss://` エンドポイントを前置きできるが、本設計では非推奨(TLS なしを前提にアプリ層で完全性を出す)
