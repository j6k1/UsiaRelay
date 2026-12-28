# USI リレー対局システム 設計書 v4.3.6(wire ver=5 のまま・純パススルー/stdin 単一ポンプ)

対象: 自宅PC の将棋エンジン(USI)を、VPS 上のリレー経由で外部 PC の GUI から利用する
実装言語: .NET (.NET 10 LTS 想定 / API は .NET 8 互換)
トランスポート: **WebSocket (ws)**。TLS/wss 不使用。暗号はアプリ層で実現

---

## 1. 目的と威胁モデル

- VPS および通信経路は**信用しない**(閲覧・改変・注入・リプレイ・切断が可能)
- 主目的は**対局中の改ざん・なりすまし防止**と、**途切れたメッセージの検出・再送**。機密性は付随的に得られる
- 鍵を知る者はユーザ本人のみ(全端末で1本の共有鍵)

## 2. 非目標(意図的な割り切り)

| 項目 | 方針 |
|---|---|
| 前方秘密性 | **持たない**。鍵漏洩時に過去通信が読めることは許容(流れるのは棋譜と思考時間) |
| 状態の永続化・復元 | **行わない**。journal / コマンド replay / 対局再開の復元機構を一切持たない(§10) |
| 端末単位の鍵分離・個別失効 | 行わない(単一ユーザ前提)。全端末同一鍵 |
| wss/TLS/証明書/ドメイン | 不使用。VPS に鍵を置かないため ACME 等も不要 |

## 3. コンポーネントとトポロジー

```
[外PC] GUI ⇄ stdio ⇄ UsiProxy ──ws── Relay(VPS) ──ws── UsiRemoteAgent(自宅PC) ⇄ stdio ⇄ USIエンジン ×N
```

| 名称 | 配置 | 性質 |
|---|---|---|
| **UsiProxy** | 外PC。**GUI が「エンジン」として起動**(人が手で起動しない) | GUI の stdio に USI を提示。1プロセス=1セッション。複数併存可。**WS 自動再接続**: sessionId・導出鍵・ring buffer は RAM に保持したまま再接続し、接続の切れ目でセッションを失わない(§10/§11) |
| **Relay (UsiRelay)** | VPS(Ubuntu / テスト時 Windows) | 多重化ルータ。**鍵を一切持たない**。ヘッダだけ見て素通し |
| **UsiRemoteAgent** | 自宅PC に常駐1プロセス | マシンごとに**WS接続は常に1本**。起動直後に接続、自動再接続。`sessionId → エンジンプロセス` を管理 |
| **USIエンジン** | UsiRemoteAgent の子プロセス | セッション単位で新規起動。**状態の復元はしない**(§10) |

本書で「エージェント」と書く場合は常に **UsiRemoteAgent**。将棋AI本体は「USIエンジン」と表記する。

## 4. 鍵と導出

| 項目 | サイズ | 生成・配置 |
|---|---|---|
| `K`(共有鍵) | 32B | `RandomNumberGenerator.GetBytes(32)` を base64。**UsiProxy と UsiRemoteAgent にのみ**配置。Relay に置かない |
| `agentId` | ≤128B | 設定値。UTF-8 文字列(詰め物なし、バイト数 ∈ [1,128])。ヘッダの可変長部に入ると**全端末で完全一致必須**。ルーティング専用で機密性なし |
| `sessionId` | 16B | 乱数。UsiProxy が起動時に生成。**対局そのものの識別子**(寿命はエンジンプロセスと同じ) |
| `nonceE` | 16B | 乱数。HS_RESP に載る responder エントロピー |
| `salt` | 32B | `sessionId \|\| nonceE` |

```
kInit = HKDF.Sha512(32, ikm=K, salt=salt, info="USIAgent/5 init->resp")   // UsiProxy 側
kResp = HKDF.Sha512(32, ikm=K, salt=salt, info="USIAgent/5 resp->init")   // UsiRemoteAgent 側
```

- **共有鍵 K をそのまま AES-GCM の鍵にしてはならない**(全期間同一鍵ではノンス衝突時に平文露出と認証サブキー漏えいが起きる)。セッションごとに導出する
- ローテーションは設定差し替え + 再接続。鍵ファイルの置き場所は Windows は `%LOCALAPPDATA%\Usia\keys.json`、Linux は `~/.local/share/usia/keys.json`。**DPAPI は使わず OS のアクセス権で保護**する(Windows: NTFS ACL で現ユーザーのみ、Linux: `chmod 600`)。RemoteAgent はどちらの OS でも動きうるため(§15)、ProtectedData など Win32 固有 API に依存しない
- プロトコル版タグ(ヘッダの `ver`=5 と HKDF info 文字列)は改訂時に**必ず対で変更**する。バージョン違いのセッションは導出鍵が別なので静かに確立失敗となる

## 5. ワイヤフォーマット(全 WebSocket メッセージ共通)

1 USI コマンド = 1 WebSocket メッセージ(`EndOfMessage` までアセンブル)。長前置は不要。

```
offset size field
0      1    ver       = 5        (不一致なら即 close 1003)
1      1    idLen     (1..128)   agentId のバイト数。ヘッダ総長 = 固定 28B + idLen
2      16   sessionId            ※対局の識別子。平文可(秘密性なし)
18     1    type
19     1    flags               bit0: 0=RELIABLE / 1=LOSSY (ストリーム種別, §9)
20     8    seq       (u64 BE)  ※平文。Relay は復号せず読むだけ
28     idLen agentId             ※UTF-8 文字列の生バイト(詰め物なし)。Relay はこれで宛先エージェントを引く
28+L   ..   body                L=idLen。AEAD時 [ciphertext][tag 16B] / 平文時 JSON
```

- ヘッダ総長 = **固定 28 バイト + idLen**(可変)。全 AEAD フレームの AAD にヘッダ全体を含める(§7)ため、Relay や第三者が `sessionId`/`seq`/`agentId` を書き換えるとタグ検証で検知される
- 設定読み込み時に agentId の UTF-8 バイト数が [1,128] かを検証し、違反は起動失敗として即座に落とす(§13)
- `seq` を平文に置くことで Relay は**何も復号せずに連番を利用できる**(再送機構はアプリ層が所有し、VPS は観測と順序保持のみ)

### 5.1 type

| type | 名称 | 暗号化 | 用途 |
|---|---|---|---|
| 0x01 | HS_INIT | 平文 `{ver, sessionId(b64), engine}` | セッション開始要求(エンジン起動を依頼) |
| 0x02 | HS_RESP | 平文 `{ver, sessionId, nonceE(b64), ok, err?}` | 応答。`err:"NO_CAPACITY"` を含む |
| 0x03 | AUTH | AEAD(空 pt) | 鍵所有の証明 = セッション確立 |
| 0x04 | DATA | AEAD | USI 行 1 本(UTF-8、CR/LF を含まない) |
| 0x05 | ACK | AEAD `{ackR:u64, ackL:u64}` | 各ストリームの連続受信済み最大 seq(cumulative) |
| 0x06 | CH_CLOSE | AEAD `{reason}` | セッション自発クローズ |
| 0x07/0x08 | PING/PONG | AEAD(空 pt。ACK は専用フレームのみで同梱しない) | 死活監視 |
| 0x10 | CTL_ENGINE_ID | 平文 `{}` | エージェントが接続・再接続直後に宣告。宣言内容はヘッダの agentId フィールドそのもの(§5) |
| 0x11/0x12 | CTL_CH_OPENED / CLOSED | 平文 | Relay→エージェントのヒント。**非信頼**(状態判断に使うな) |
| 0x13 | CTL_ERR | 平文 `{code, sessionId?, droppedFrom?, droppedTo?}` | `BUFFER_OVERFLOW` 等の転送系通知 |

## 6. ハンドシェイク(セッション単位)

```
1. P→A HS_INIT {ver:5, sessionId, engine:"gyo"}
2. A   : maxEngines と空きを確認 → **エンジンプロセスを起動するだけで、生存すれば ok と応答**(v4.3.5 純パススルー。
         エージェントは `usi`/`isready` を自送しない——`usi` にプロセスあたり一度しか応答しないエンジン(tiger)で
         内部 probe が唯一の応答を食い、GUI が id/option を取れなくなるため。§14)。USI プロトコルは確立後の
         GUI の最初のコマンドから始まる。起動直後に即終了した場合のみ HS_RESP {ok:false, err:"ENGINE_START_FAILED"}
         満杯なら HS_RESP {ok:false, err:"NO_CAPACITY"}(拒否通知は平文のまま。偽造は VPS が自ら切断するのと同等で §2 が許容済み)
3. A→P HS_RESP {ver:5, sessionId, nonceE, ok:true | err}
4. 双方 salt=sessionId||nonceE から kInit/kResp を導出
   T = SHA256(be32(len(HS_INIT.body)) || HS_INIT.body || be32(len(HS_RESP.body)) || HS_RESP.body)
5. P→A AUTH (key=kInit, seq=0, aad="HS"||header||T)
   A→P AUTH (key=kResp, seq=0, aad="HS"||header||T)
6. 双方のタグ復号成功で Established。拒否(NO_CAPACITY 等)は平文通知のまま——偽造拒否は VPS が単に切断するのと等価で §2 の許容範囲
```

- AUTH 失敗 = **即 close(1008)**。Established 前の DATA/ACK/PING は即 close
- `seq=0` は AUTH に予約。**AEAD フレームはストリームごとに seq を 1 から単調増加**(DATA/ACK/CH_CLOSE/PING が同一カウンタを共有)。ストリーム間でカウンタが独立なため、ノンスには §7 の通り streamTag を載せて衝突を防ぐ
- JSON 平文 body は「キー出現順固定・空白なし」で生成(T の決定に使うため両端のバイト一致が必須)

## 7. AEAD と AAD

```
AesGcm(kDir).Encrypt(nonce = streamTag || be24(0) || be64(seq),  // 1+3+8=12B. streamTag = flags & 1
                    pt    = payload,
                    tag   = 16B,
                    aad   = label(2B) || header(28+idLen))       // AUTH のみ +T を追加
```

| type | key | nonce | aad |
|---|---|---|---|
| AUTH | kInit / kResp | `0*12` (seq=0) | `"HS" \|\| header \|\| T` |
| DATA | kDir | streamTag \|\| seq | `"DT" \|\| header` |
| ACK | kDir | streamTag \|\| seq | `"AK" \|\| header` |
| CH_CLOSE | kDir | streamTag \|\| seq | `"CL" \|\| header` |
| PING/PONG | kDir | streamTag \|\| seq | `"PP" \|\| header` |

- **`nonce[0] = flags & 1`(streamTag)が必須**。AEAD の seq はストリーム独立に単調増加(§6)なので、この 1 バイトがないと RELIABLE と LOSSY が「同一鍵・同一ノンス」で衝突し、キーストリーム再利用→平文 XOR 露出と偽造が可能になる。AUTH(seq=0)は全ゼロノンスのままで、1 開始の DATA とは衝突しない
- label は ASCII 2 バイト固定 `"HS" "DT" "AK" "CL" "PP"`。type が header に含まれるため二重に束縛される(安全側)
- **両方の鍵で復号を試す実装は禁止**。header の type と自角色から使う鍵と label を一義的に決める
- `AesGcm.Decrypt` の例外 = 改ざん。**即 close(1002)**、平文ログなし

## 8. 受信側の検証手順

```csharp
var h = ParseHeader(frame);                 // ver/agentId/sessionId/type/flags/seq + header(28+idLen) を保持
if (h.ver != 5 || h.agentId != expectedAgent) Close(1003);   // agentId はバイト列完全一致
switch (h.type) {
  case HS_INIT or HS_RESP: if (state >= Established) Close(1008); HandleHandshake(h, body); break;
  case AUTH: EstablishOrClose(h, body); break;   // Established 中の AUTH 受信 = 重複ハンドシェイク、close(1008)(§6.5)
  case CTL_ENGINE_ID or CTL_CH_OPENED or CTL_CH_CLOSED or CTL_ERR /* 平文の転送系通知 */: HandleControl(h, body); break;
  default /* AEAD */: {
    if (state < AuthSent) Close(1008);                               // 確立前のフレーム拒否
    var stream = (h.flags & 1) == 0 ? RELIABLE : LOSSY;
    var expected = Expected(stream, dir);
    if (h.seq == expected) {
        try { pt = Aead.Decrypt(kRecv, Nonce(h.seq), ctTag, Aad(label, h)); }
        catch (CryptographicException) { Close(1002); return; }      // 改ざん: 切断・平文ログなし
        Deliver(stream, pt); AdvanceExpected(stream);                // 復号成功後にのみ進める
    } else if (h.seq < expected) { /* 重複: 再送で正常に発生。黙って破棄 */ }
    else if (stream == LOSSY) { AdvanceExpected(stream); Metric("lossy_gap"); }   // 欠落許容
    else { StallGuard.Start(); }                                     // RELIABLE の空洞 → §9 で処理(即時致命ではない)
  }
}
```

- `expected` は**復号成功後にのみ**進める(失敗時に進めると正当フレームを永久に受け取れなくなる)
- リプレイ(counter 逆行)= 無視、タグ不一致 = 切断。両者を混同しない
- 受信ループは直列なのでロック不要。**送信側は seq を `Interlocked.Increment` で予約**してから暗号化する

## 9. 信頼性:2系統ストリームと再送(本設計の主目的)

### 9.1 分類(エンドポイントの stdio リーダが行う。VPS は flags バイトを見るだけで内容を知りません)

| ストリーム | USI コマンド | ring buffer / 再送 / gap判定 |
|---|---|---|
| **RELIABLE** (flags bit0=0) | GUI→: `position` `go` `stop` `setoption` `isready` `ucinewgame` `quit`<br>エンジン→: **`bestmove`** `readyok` + ハンドシェイク出力 `id...` `option...` `usiok`(v4.3.5) | あり(必須) |
| **LOSSY** (bit0=1) | `info ...`(探索中の中継出力)、その他状態を変えない出力 | なし。欠落しても gap 判定せず破棄してよい(メトリクスのみ) |

- 分類を間違えると致命的。**盤面・思考結果に影響する行はすべて RELIABLE**。`info` は LOSSY にしないと深い探索で ring buffer を枯渇させ、正常対局中に RETRY_EXHAUSTED を誘発する
- 既定の向きを分ける: **エンジン→GUI の未知出力のみ LOSSY**(表示専用で安全側)。逆に **GUI→エンジンの未知コマンドは RELIABLE 既定**(`stop` のような致命コマンドの読み落とし防止。GUI 発信は低頻度なので ring buffer 枯渇の懸念なし)。エンジン側 RELIABLE は上記ホワイトリストで固定
- v4.3.5: ハンドシェイク出力(`id`/`option`/`usiok`)を RELIABLE に格上げ——純パススルー(§6)では確立時 flush という再送メカニズムが無くなり配送保証が要るため。有界で起動時にしか現れないので `info` のような ring 圧迫にはならない

### 9.2 ACK と再送(RELIABLE のみ)

```
送信側: ストリームごとに ring buffer(RAM, 既定 512f / 8MB)へ [seq, フレーム] を保持。ack 済みから解放
受信側: type=0x05 AEAD {ackR, ackL} を cumulative で返す(データ受信のたび更新、最低でも RTT に1回)
        ACK は失っても重複再送になるだけで無害(dedupe が吸収)

再送トリガ
  ・WS 再接続完了 → peer の ACK を受けるまで新規 DATA を送らない。acked+1 から未ackを
    **同一 seq・同一バイト列のまま**昇順に再送し、flush 後に通常送信へ復帰(MUST)
  ・RTO: sentMax > acked が rtoBaseMs×2^attempt(上限 8s)継続 → go-back-N で再送。試行上限 retryMaxAttempts
  ・超過 → CH_CLOSE{RETRY_EXHAUSTED}(GUI 側は組み直し)

空洞(stall)の扱い: RELIABLE の seq > expected は受理せず ACK を返し続けて再送を待つ。
  stallRetriggerMs(=2×rto)ごとに ACK を再送して促す。gapUnrecoverableMs(既定8s)でも埋まらない場合のみ切断。
```

- 「再接続後は未 ack の再送が終わるまで新規 DATA を混ぜない」を MUST とすれば、受信側に out-of-order バッファは不要(`seq > expected` は常に stall 意味論になる)
- **重複配信は安全**:GUI が `bestmove` を処理済みでも ACK が届かず再送が来れば `seq < expected` で破棄され、二重着手は起きない。逆向きの `go` 消失(エンジンが無応答に見える)も同じ機構で検出・回復する
- **GUI の終了**:stdin EOF で Proxy はまず `quit`(RELIABLE)を送り、ACK か 2×rtoBaseMs まで待ってから WS を閉じる(MUST)。Proxy が先に死んで quit 不達の場合は §9.3 の parking→LRU/上限時間でエンジンが回収される
- **ring に載るのは DATA だけではない**:共有 seq を消費する RELIABLE フレーム(ACK/PING/PONG/CH_CLOSE)も**無条件に ring へ**。制御フレームを再送源から外すと(同種差し替え式を含む)、紛失した seq が永久に復元されず peer 側に空洞が残って go-back-N が壊れる(v4.3 実装で確定・回帰テスト済み)

### 9.3 parking(GUI link 消失中)

```
エンジンは kill しない(park)。思考していないエンジンの CPU はほぼゼロなので RAM だけで許容できる。
  → スリープ/ネットワーク切断からの復帰時、エンジン状態は無傷のまま bestmove を即配送できる
peer がいない状態での思考は searchWithoutPeerSec(既定600s)まで。超過は quit + セッション破棄(CPU保護)
maxEngines に空きが必要なときのみ、最も古い切断中セッションを LRU で退避 → quit + CH_CLOSE{EVICTED}
```

- parking 中は ring の再送・RTO/pong/gap のエスカレーションを止めるだけでなく、**周期性 ACK の新規生成も停止**する(中継先がないのに seq を消費し続け、復帰時に ACK の間で seq が空洞になる)。復帰後最初の受信で coalesce ACK を返し、RTO ベースラインはリセット(v4.3 実装で確定)
- parking の開始/終了は relay の CTL_CH_OPENED/CLOSED ヒント(§5.1 非信頼)を在席判定に使う。ヒントを逃しても transport 切断検知や疎通失敗から同じ状態に収束する(ヒントは最適化であって正典ではない)

## 10. クリーンスタート方針と障害マトリクス

**UsiRemoteAgent は起動時に必ずまっさらな状態で開始する。** journal・replay・"中断した対局の復元" は行わない。前提コマンド(`ucinewgame`/`position`)を受け取っていないエンジンを復元しようとする方が壊れた状態を生むため、異常系は初期状態として扱う。

```
起動時: WS 接続 + CTL_ENGINE_ID のみ。セッション 0 件、エンジンプロセス 0 個
GUI 接続 → ハンドシェイク → その sessionId 用のエンジンを新規起動。以後 RAM の状態のみで動作
エンジン子プロセスが異常終了 → そのセッションは CH_CLOSE{ENGINE_DIED} + コメント行で理由を通知して終わり
                                (同じ対局への復活は試みない。次対局は新 sessionId で新プロセス)
```

USI はコメント行 `#` を無視するため、**GUI のログに理由を出す正当なチャネル**として使う(`# USIAgent: engine died, session closed`)。「無言で応答が無い」状態を明確なメッセージに変える。

| 事象 | エンジン/プロセス | 対局継続 |
|---|---|---|
| ノートPCスリープ / Wi-Fi切断 / LB・NAT アイドル切れ | 生存 | **○ parking で無傷**(自宅PC側スリープも RAM 保持のため無関係。長考は止まる) |
| VPS の再起動 / LB アイドル切断 | 生存 | **○** 再接続後、未 ack を順序どおり再送 |
| UsiRemoteAgent のクラッシュ / 手動再起動 / Windows Update / 停電 | **死亡** | **×**。まっさら起動(§10)。以後の対局は新 sessionId |
| USIエンジンの異常終了 | エンジンのみ死亡 | **×**(そのセッション) |
| UsiProxy / GUI プロセス死 | 死亡 | **×**(GUI 側に棋譜と gameId の永続化を期待できないため) |

可用性の実質的要件は「UsiRemoteAgent を生かし続けること」だが、**常駐インフラは作らない(手動起動原則)**。

- **UsiRemoteAgent**: ユーザーログオン後、ショートカット/バッチで手動起動。マシン再起動時は、帰宅・リモートログオンまでエージェント不在=対話不能のままとする(v4.2 のまっさら起動思想そのもの。自動復旧を試みない)
- **例外落下の自動再開(任意)**: 下記 watchdog バッチを手動起動すれば、コンソールウィンドウを開いているかぎり非処理例外でも数秒後に自動再実行される。ウィンドウを閉めれば停止。タスクスケジューラやサービスは使わない
  ```bat
  @echo off
  :loop
  "%LOCALAPPDATA%\Usia\UsiRemoteAgent.exe" >> "%LOCALAPPDATA%\Usia\agent.log" 2>&1
  if %ERRORLEVEL% EQU 0 exit /b
  rem 設定エラー(終了コード2)はループ停止。それ以外の非ゼロ=例外落下とみなし再開
  if %ERRORLEVEL% EQU 2 exit /b 2
  timeout /t 3 /nobreak >nul
  goto loop
  ```
  エージェント側は未処理例外を catch-all ハンドラでログしてから非ゼロ終了すること(握りつぶして幽霊状態にならない。§10 クリーンスタート)
- **Relay**: 本番 VPS(Ubuntu)のみ `systemd`(`Restart=always`)。リモート操作できる前提なのでこれで十分。開発・テストの Windows では手動起動でよい(§15)
- **UsiProxy**: GUI がエンジンプロセスとして起動するため、常駐機構は不要(§3)
- 対局中のマシン再起動対策として Windows Update のアクティブ時間帯/一時停止を設定しておく(従来どおり)

## 11. Relay(VPS)の責務と禁止事項

```
読む: header(固定 28B + idLen)のみ。body(ct||tag16)は一切触れず byte-for-byte で転送。順序を変えない
保持する鍵: なし(relayKey も含めて不要)
Registry: agentId → EngineLink(WS1本) / (agentId,sessionId) → GuiLink?
  ・CTL_ENGINE_ID で登録。生存中の重複 agentId は拒否(close 1008)、dead 判定済みなら置換
  ・チャネルは遅延生成: 未登録の (agentId,sessionId) を受けたら作る
    → VPS 再起動後も再ハンドシェイクなしで復旧できる(AEAD が通らなければ無害)。GuiLink も受信フレームのヘッダから遅延再構築され、UsiProxy 側はセッション状態を RAM に保ったまま WS を再接続する(§3)
キュー(agent link down 時): GUI→エージェント方向のみ FIFO。上限 sessionQueueFrames/Bytes。
  ・超過時は**新規を捨て** CTL_ERR{BUFFER_OVERFLOW, droppedFrom, droppedTo} を通知(E2E 側は stall→再送、または RETRY_EXHAUSTED に落ちて整合)
  ・再接続後は受付順を変えず flush(MUST)。エージェント→GUI 方向はキューしない(古い bestmove の後送りは有害)
ログ: agentId/sessionId/seq/type/バイト数のみ。平文・鍵は一切出さない
```

**Relay は判定者にしてはいけない。** gap を見つけても `droppedFrom/droppedTo` とメトリクス(`gap_total`, `drop_total`)に出すだけで、制御判断には使わない(信用できないため)。正誤の裁定は常に対話する両端のみが行う。

## 12. パラメータ

| 設定 | 既定 | 用途 |
|---|---|---|
| `maxEngines` | 2(コア数次第) | 同時エンジン=セッション上限。evict はこの内の LRU |
| `searchWithoutPeerSec` | 600 | peer なしで思考を継続する上限(CPU保護) |
| `ringBufferFrames / Bytes` | 512 / 8MB | RELIABLE のみ(LOSSY は載せない) |
| `rtoBaseMs / retryMaxAttempts` | 1500 / 6 | 再送。指数バックオフ上限 8s |
| `stallRetriggerMs / gapUnrecoverableMs` | 2×rto / 8000 | RELIABLE 空洞の促進と最終エスカレーション |
| `pingIdleMs / pongTimeoutMs` | 20000 / 10000 | アプリ層死活監視 |
| `handshakeTimeoutMs` | 15000 | HS_INIT→AUTH。§6 step2 のエンジン起動〜isready 完了を待つため余裕を取り 5s→15s(エンジン別上書きは未決、§17) |
| `maxFrameBytes` | 65536 | WebSocket メッセージ 1 通の上限(header 込み)。超過は受信側 close(1009)。**実装上注意**: .NET の `ClientWebSocketOptions` に `MaxReceivedMessageSize` は存在しない(WCF と混同しやすい)。`ReceiveAsync` のバッファは呼び出し側が持つだけなので、累積メッセージ組み立て時に上限を超えたらその場で close(1009) する実装が必須(v4.3 実装確認済み) |
| `sessionQueueFrames / Bytes`(VPS) | 64 / 256KB(per session)、全体 8MB | agent link down 時の保持 |
| `maxPendingHandshakes`(VPS) | 8、IP あたり 10/min(`Microsoft.AspNetCore.RateLimiting`) | スキャナ対策。**可用性**目的であり認証の補強ではない(32B鍵のため総当たりは計算量的に不可能) |

## 13. 設定ファイル

**UsiRemoteAgent**(自宅PC) — `remoteagent.json`
```json
{ "endpoint": "ws://vps-host:8710/relay",
  "agentId": "home-shogi-01",
  "keyB64": "<32B base64>",
  "maxEngines": 2, "searchWithoutPeerSec": 600,
  "engines": [ { "id": "gyo", "path": "C:/shogi/gyoenjin.exe" } ],
  "defaultEngine": "gyo" }
```

**UsiProxy**(各 GUI と 1:1。GUI のエンジン設定に本プロセスを指定) — `guiproxy.json`
```json
{ "endpoint": "ws://vps-host:8710/relay",
  "agentId": "home-shogi-01",
  "keyB64": "<同一の32B base64>",
  "engine": "gyo" }
```

**Relay**(VPS) — **鍵を持たない** `relay.json`
```json
{ "listenUrls": ["http://0.0.0.0:8710"],
  "maxPendingHandshakes": 8, "sessionQueueFrames": 64, "sessionQueueBytes": 262144 }
```

- `agentId` に機密性はないが**全端末でバイト列完全一致**が必要。UTF-8 で 1〜128 バイトに収まることを設定読み込み時に検証し、不一致・超過は CTL_ERR または起動失敗として自己診断する(設定ミスを即検出)

## 14. USI テキストと入出力の注意(.NET)

- **UTF-8 を明示指定**(Windows の CP932 環境で日本語棋士名・棋譜が文字化けする)
- 転送時は**行終端 CR/LF を含めない**(1 メッセージ = 1 コマンド)。受信側は LF で再結合して stdio に渡す(エンジンの改行差異を吸収)
- `RedirectStandardInput/Output` に加え **stderr も必ず読むか捨てる**(溜まるとデッドロック)
- **`usi` への応答は `usiok`**(正式定義: shogidokoro2.stars.ne.jp/usi.html。チェス UCI の `uciok` ではない)。v4.3.1 実装までは `uciok` を待っていたバグがあり、準拠エンジン(将棋所登録可能なもの)を無応答と誤認して拒否していた。v4.3.2 で **両トークン許容**に修正(UCI 移植で `uciok` を返す引擎の救済)。ハンドシェイク失敗時、エージェントは捕捉済み stdout と stderr プレビューを上限付き(12 行・各行 200 字)でログにダンプする
- underlying socket の **TCP_NODELAY を有効化**(USI は 1 行が短い。Nagle+遅延ACK で往復に数十ms乗り、対局クロックを壊す)。`ClientWebSocketOptions.KeepAliveInterval` も設定しアプリ層 PING と併用
- **.NET 10 の `Console.In.ReadLineAsync(CancellationToken)` はリダイレクト済み stdin に対して同期的にブロックする**。async メソッドの同期プロローグで素直に呼ぶと呼び出し側スレッドが凍り、並行待受していた終了シグナル(exitTcs 等)が見えないまま EOF まで居座る(e2e phase B で発見)。UsiProxy は stdin ポンプを `Task.Run` で別スレッドに逃がして回避している
- **純パススルー・内容変換ゼロ(v4.3.5)**: エージェントは `usi`/`isready` を自発送信しない(§6)。HS はプロセス生存確認だけで ok を返し、以降はエンジン stdout をそのまま転送する。重複ブロックは GUI が自ら `usi` を複数回送ったときに限り、応答も 1:1 で増える = direct-launch と同一の挙動なので介入しない。一時導入した状態付き exactly-once フィルタは、ブロック途中(`option` 以降・`usiok`)まで殺す退歩を起こしたため撤去——透明性優先。確立前に出た出力(non-spec な前置き print)のみ保険で buffer し Established 時に RELIABLE flush
- **「エンジンが USI を話さない/応答しない」は HS では弾かず wdog で検出(v4.3.5)**: GUI の最初の `usi` 転送後 12s 以内にハンドシェイク出力がなければコメント行 + CH_CLOSE{ENGINE_NO_USIOK}、`isready` 転送後に readyok がなければ {ENGINE_NO_READYOK}。いずれも agent ログに stdout/stderr を上限ダンプ(切分け材料)
- **エンジン stdin への書き込みは単一ポンプで直列化 MUST**: フレーム到着ごとに `StreamWriter.WriteAsync` を fire-and-forget で多重起動してはいけない。StreamWriter はスレッドセーフではなく、burst(確立時 flush、将棋所の `setoption×N → position → go` 連打)で**例外なく行が黙って消える**(現場症状: `go` がエンジンに届かず「engine lines since go = 0」)。受信経路はチャネルに積むだけにして、専任ポンプが行単位 write+flush を不可分に直列実行する。quit を含むすべての stdin 書き込みがこのポンプ経由でなければならない(順序=到着順の保証)

## 15. .NET API とプロジェクト構成

| 用途 | クラス(標準ライブラリのみ) |
|---|---|
| AEAD | `System.Security.Cryptography.AesGcm` |
| KDF / ハッシュ | `HKDF`(Sha512)、`SHA256.HashData` |
| 乱数 / 比較 | `RandomNumberGenerator.GetBytes/Fill`、`CryptographicOperations.FixedTimeEquals` |
| WebSocket | `ClientWebSocket` / ASP.NET Core `UseWebSockets` + `Microsoft.AspNetCore.RateLimiting` |

```
UsiaRelay.sln
├─ Usia.Shared/         header / AEAD チャネル / 2系統ストリーム+ACK+ring buffer / 状態機械 + テスト
├─ Usia.Relay/          VPS。Minimal API + WebSockets + RateLimiting。systemd(Restart=always)、journald に平文なし
├─ Usia.RemoteAgent/    エンジン子プロセス管理、sessionId↔プロセス対応表、WS1本+自動再接続(backoff 1s→60s, ±30%ジッタ)
└─ Usia.Proxy/          GUI 用 stdio façade、WS クライアント
```
- サード製暗号依存はゼロ。Bridge 2つは `dotnet publish --self-contained`(外部 PC にランタイムを入れない)、Relay は framework-dependent
- プラットフォーム: **UsiRemoteAgent は Windows 標準・Linux 対応必須**(エンジン子プロセス制御は `System.Diagnostics.Process` の共通面のみ使い、Win32 固有 API を共有部に入れない)。UsiProxy は原則 Windows だが実質クロスプラットフォーム。publish RID は `win-x64` / `linux-x64`(RemoteAgent)、`win-x64`(Proxy)
- Relay は Ubuntu で運用し開発・テストは Windows(同一コード)。差異はヘッダのバイト順と改行処理に限られる

## 16. テスト必須項目

1. **テストベクトル**(固定入力→期待暗号文)を Shared に保持し、Windows と Ubuntu で同一結果を確認(`seq` の BE、`info` 文字列、T の正規化、ヘッダ順のズレは実機接続まで静かに壊れる)。必ず含めるもの: **ストリームを跨いだ同一 seq のペア**(§7 streamTag のノンス分離)と**長め agentId(例 40B)**の AAD バインド一致
2. タグ1ビット改ざん → close(1002)/平文ログなし
3. `seq` 逆行=無視 / RELIABLE のジャンプ=stall→再送で回復 / gapUnrecoverableMs 超=切断
4. AUTH を DATA に流用、他セッションの暗号文を持ち込み → 拒否(AAD 束縛)
5. Relay が `sessionId`/`seq` を書き換えたケース → 両端が検知して切断
6. ハンドシェイク完了前の DATA/PING → 即切断
7. エージェント WS 強制切断→再接続で ring buffer から同一 seq・順序どおり再送され、**bestmove が重複せず欠落しない**こと
8. `go` を失させたケースでも RTO 再送でエンジンが起動し bestmove が届くこと。同様に **`stop` の消失**も RELIABLE 再送で回復し、エンジンが正常に停止すること(§9.1 分類の回帰テスト)
9. RELIABLE/LOSSY 分類:深い探索(`info` 多量)で ring buffer が枯渇しないこと。`maxEngines` 超過時に `NO_CAPACITY`(平文、§6)が返り、以降の新 sessionId リトライが成功すること
10. Relay 再起動 → CTL_ENGINE_ID の再宣告だけで進行中のセッションが復旧すること
11. UsiRemoteAgent を kill して起動し直し、**まっさら状態から新セッションが正常に立つこと**(旧セッションの残骸に影響されない)。watchdog バッチ使用時は数秒以内に自動再開されることも確認。この手順は **Linux 上の RemoteAgent でも 1 通り Smoke 実行する**(§15 クロスプラットフォーム)

## 17. 既知の限界と未決事項

**限界(意図的)**
- 前方秘密性なし。鍵漏洩時に過去通信は読める
- UsiRemoteAgent / GUI のプロセス死、および PC の再起動では対局は復旧しない(§10)
- 暗号化してもタイミング・通信量(VPS 側のログ)は漏れる

**未決(実装前に確定)**
- `maxEngines` と RAM 上限(エンジン実体のメモリ使用量の目安が必要)
- `searchWithoutPeerSec` の妥当値(長考型の持ち時間を使うか)
- `handshakeTimeoutMs` のエンジン別上書き(大きな定数評価を持つエンジンの起動計測後)
- エンジン用 setoption の透過欄(当面はエンジン既定値+接続後 RELIABLE 配信で足りるか様子見)

## 変更履歴

| バージョン | 主な変更 |
|---|---|
| v4.0 | 単一共有鍵 + セッション別 HKDF 導出。平文ヘッダに `seq`(VPS は復号不要)。ACK/RTO/GBN 再送。VPS に鍵を置かない |
| v4.1 | RELIABLE/LOSSY の2系統化(`info` で ring buffer が枯渇する問題への対応)、journal と gameId を導入 |
| **v4.2** | **状態の永続化を全面撤廃**(journal・コマンド replay・gameId・RESUME・SUSPENDED・resultRetentionSec を削除)。異常系はまっさら起動とする方針を確定。parking(生存中はエンジンを kill しない)を追加。ヘッダ 35 バイトに統一 |
| **v4.3** | **AES-GCM ノンスのストリーム間衝突を修正**(§7 nonce[0]=streamTag)。`agentId` を可変長 ≤128B に拡張しヘッダ=固定 28B+idLen(wire ver=5、HKDF info も対で更新)。RELIABLE に `stop` 追加+方向別既定分類。NO_CAPACITY は平文通知に確定(偽造=切断と等価)。UsiProxy の WS 自動再接続と quit flush 順序を明文化。CTL_* の受信分岐・PING/PONG body・maxFrameBytes を定義、handshakeTimeoutMs 5s→15s。**運用は手動起動原則に確定**(RemoteAgent は任意で watchdog バッチ、Relay 本番のみ systemd、DPAPI 廃止→OS ファイル権限) |
| **v4.3.1** | **ワイヤ変更なしの実装確定**:ring は全 RELIABLE フレーム(ACK/PING/PONG/CH_CLOSE 含む)を保持——制御フレームの差し替え式は go-back-N の空洞を作るため却下(§9.2)。parking 中は周期性 ACK の生成も停止(§9.3)。`ClientWebSocketOptions.MaxReceivedMessageSize` は .NET に存在しないので maxFrameBytes は受信組み立て時に強制(§12)。.NET 10 `Console.In.ReadLineAsync(ct)` の同期ブロック回避と起動出力の二重表示を明記(§14)。e2e スモーク 3 フェーズ(確立/NO_CAPACITY/Relay 再起動透過復旧)全パス |
| **v4.3.2** | **バグ修正: `usi` 応答トークンを `usiok` として確定**(§14。正式定義 shogidokoro2.stars.ne.jp/usi.html。v4.3.1 までは UCI の `uciok` を誤って待ち受け、仕様準拠エンジンを拒否していた)。実装は `usiok`/`uciok` 両許容・拒否理由文字列を `ENGINE_NO_USIOK` に変更(自由文字列なのでワイヤ互換への影響なし)。エンジン起動時に子プロセスの実 cwd をログへ、ハンドシェイク失敗時に stdout/stderr 上限ダンプを追加(診断) |
| v4.3.3 | (実験・**即撤回**) ハンドシェイクで捕捉した起動出力の GUI 配送を抑制し、二重表示を排除しようとした。実運用エンジン(tiger)は `usi` にプロセスあたり一度しか応答せず、エージェントが内部ハンドシェイクで消費すると GUI が id/option を永遠に取得できず将棋所がエンジン再作成を繰り返した。v4.3.4 で撤回 |
| **v4.3.4** | **v4.3.3 の抑制を撤回し Established 時の RELIABLE flush を復旧**(§14 に戻る)。起動出力の二重表示は USI クライアント側で許容されるため単純さ優先で受け入れる。併せて探索心拍ログを追加: 探索中 ~15s 周期で経過秒と go 以降のエンジン stdout 行数をエージェントログへ出し、「エンジンが無応答」vs「リレー/プロキシが取りこぼし」を現場で切り分けられるようにした(ワイヤ変更なし) |
| **v4.3.5** | **§6/§14 を純パススルーへ——エージェントは usi/isready を自発送らない**。tiger 実測(`usi` にプロセスあたり一度だけ応答): 内部 probe が唯一の応答を消費し GUI が id/option を取れず登録失敗・エンジン再作成ループ。v4.3.3(抑制)/v4.3.4(flush)ともに対症療法の域を出なかったので設計自体を変更。HS はプロセス生存確認のみで ok、プロトコルは確立後の GUI 初コマンドから(direct-launch と同一の見え方)。エンジン→GUI は**内容変換ゼロ**——一時導入した exactly-once フィルタはブロック途中(`option` 以降・`usiok`)まで殺す退歩(GUI に `id name tiger` の 1 行しか届かない)を起こし撤去。重複ブロックは GUI が usi を複数回送った場合のみで direct-launch と同一挙動。`id`/`option`/`usiok` を RELIABLE へ格上げ(§9.1——flush という再送手段がパススルーでは消えるため)。エンジン無応答は HS 拒否ではなく確立後 wdog(12s)でコメント行+CH_CLOSE{ENGINE_NO_USIOK/ENGINE_NO_READYOK}。stdout/stderr ダンプと探索心拍ログは維持 |
| **v4.3.6** | **バグ修正: エンジン stdin への書き込みを単一ポンプ直列化 MUST に**(§14、ワイヤ変更なし)。フレーム到着ごとに `StreamWriter.WriteAsync` を fire-and-forget で呼んでいた実装は、burst(確立時 flush・将棋所の setoption→position→go 連打)で StreamWriter の非スレッドセーフ性により**例外なく行を黙って落としていた**(現場症状: `go` がエンジンに届かず「engine lines since go = 0」。e2e でも usi×2+go のうち seq2/seq4 が消失)。受信経路はチャネルに積むだけにし、専任ポンプが行単位 write+flush を不可分に直列実行。quit も含む全 stdin 書き込みを同一ポンプ経由(順序=到着順)へ統一。e2e phase A/B/C 全パス(bestmove 到達・pass-through 2 ブロック・透過復旧を再確認) |
