# PenGimmick

トリガーの押し込みで線の強弱がつく、VRChat アバター用のペンギミックです（Modular Avatar 対応・Quest 対応）。

- トリガーの押し込みで線の強弱（筆圧）。押し込みのぶれをならす「強弱のなめらかさ」付き
- 色相・彩度・明度・透明度をラジアルで滑らかに選べる。描いた線の色・太さはあとから変わらない
- ペンを持つ手のグリップで 1 本ずつ取り消し。デスクトップは左クリックで描き、右クリックで取り消し
- 右手用・左手用、PC 版・Quest 版

## ダウンロード

- BOOTH: （公開後に URL を記入）
- GitHub: [Releases](../../releases) の `PenGimmick_vX.X.X.zip`

使い方は [Assets/Hexaya/PenGimmick/README.md](Assets/Hexaya/PenGimmick/README.md) を見てください。

## 動作環境

- VRChat SDK - Avatars 3.10 以降
- Modular Avatar 1.20 以降
- 入力ツール: Windows（VR は SteamVR）

## リポジトリの中身

このリポジトリは、PenGimmick を作るための Unity プロジェクト（VCC / ALCOM のアバタープロジェクト）です。

| パス | 中身 |
|---|---|
| `Assets/Hexaya/PenGimmick/Prefabs/` | アバターに入れるプレハブ |
| `Assets/Hexaya/PenGimmick/InputTool/` | トリガー・マウスの入力を OSC で VRChat に送るツール（PowerShell + C#） |
| `Assets/Hexaya/PenGimmick/Shaders/` | ペンと線のシェーダー |
| `Assets/Hexaya/PenGimmick/Editor/` | プレハブ・アニメーター・メニューを作る生成スクリプト |
| `Assets/Hexaya/PenGimmick/{Animations,Menu,Materials,Models}/` | 生成スクリプトが作ったアセット |
| `Packages/vpm-manifest.json` | 必要な VPM パッケージ |

### 開発

1. このリポジトリを clone して、VCC / ALCOM の「Add Existing Project」で追加し、パッケージを入れる
2. Unity で開き、`Tools > PenGimmick > Build Prefab` で作り直す
3. `Tools > PenGimmick > Export UnityPackage` で unitypackage を書き出す

仕組みや調整できる値は [Editor/DEVELOPER.md](Assets/Hexaya/PenGimmick/Editor/DEVELOPER.md) にまとめています。

## ライセンス

[MIT License](Assets/Hexaya/PenGimmick/LICENSE.txt)

制作: ヘキサ屋（X: [@hexaVRCshop](https://x.com/hexaVRCshop)）
