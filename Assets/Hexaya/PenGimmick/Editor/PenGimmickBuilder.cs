// ペンギミックのプレハブ・アニメーター・メニューを一括生成する
// メニュー: Tools > PenGimmick > Build Prefab
//
// 仕組み
//  - 線はワールド空間のパーティクル（Trails の Ribbon モード）で描く。粒ごとに色と太さを持つので、
//    途中で色や太さを変えても書いた線は変わらない。
//  - 色は頂点カラーに (色相, 彩度, 明度, 透明度) をそのまま入れ、PenInk シェーダーで RGB に変換する。
//    4 つの値がそれぞれ別のチャンネルなので、レイヤー同士がぶつからず滑らかに変えられる。
//  - ペンを動かす速さは、ペン先に付けた PhysBone の遅れ（_Angle パラメーター）で測る。
//  - ストロークの始めと終わりに透明な粒を出して、前の線とつながらないようにしている。
//  - 描く: PenInput ツール（OSC）が書く Pen/Draw（左クリック長押し・描く手のトリガー）。
//    アバターだけではマウスのクリックもトリガー単体も読めないため、ツールなしの予備としてジェスチャーでも描ける
//    （描く手をグーにしてトリガーを押し込む。デスクトップは Shift+F2 などで描く手をグー）。
//  - 取り消し: Pen/Undo（右クリック・ペンを持つ手のグリップ）、または反対の手のグー。粒は 1 本ずつ消せないので、線ごとに番号を粒の回転に入れ、
//    取り消した番号の範囲をインクのシェーダーで隠す。範囲は最大 UndoSlots 個（連続して取り消すと 1 つにまとまる）。
//  - デスクトップでは手が動かないので、ペン先（インク）を視線の先に移す。
//  - Quest 版（PenGimmick_Quest*.prefab）は Quest のアバターで使えるシェーダーだけで作る。
//    色相・彩度・明度から RGB への変換をアニメーター（入れ子の 1D Blend Tree）で行い、粒に RGB を直接入れる。
//    独自シェーダーが使えないため、取り消し（線を隠す）・丸い線端・ペンの窓の透明度表示はない。
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using nadena.dev.modular_avatar.core;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using VRC.SDKBase;
using Object = UnityEngine.Object;

namespace PenGimmick.Editor
{
    public static class PenGimmickBuilder
    {
        // ---- 調整用の定数 ----
        // フォルダ構成（VRChat 向け配布物によくある Assets/作者/商品名/種類別 の形）
        const string Root = "Assets/Hexaya/PenGimmick";
        const string PrefabDir = Root + "/Prefabs";
        const string AnimDir = Root + "/Animations";      // アニメーター
        const string ClipDir = AnimDir + "/Clips";        // アニメーションクリップ
        const string TreeDir = AnimDir + "/BlendTrees";   // MA Merge Blend Tree で入れる Blend Tree
        const string MenuDir = Root + "/Menu";            // Expression Menu
        const string IconDir = MenuDir + "/Icons";        // メニューのアイコン
        const string MatDir = Root + "/Materials";
        const string MeshDir = Root + "/Models";
        const string ToolDir = Root + "/InputTool";       // 入力ツール（OSC）
        const string DevDir = Root + "/Editor";           // 生成スクリプト・確認用シーン・開発者向けメモ（配布しない）
        const string PrefabPath = PrefabDir + "/PenGimmick.prefab";          // 右手で持つ版
        const string PrefabPathLeft = PrefabDir + "/PenGimmick_Left.prefab"; // 左手で持つ版
        const string QuestPrefabPath = PrefabDir + "/PenGimmick_Quest.prefab";          // Quest 版（右手）
        const string QuestPrefabPathLeft = PrefabDir + "/PenGimmick_Quest_Left.prefab"; // Quest 版（左手）
        static readonly string[] AllPrefabPaths = { PrefabPath, PrefabPathLeft, QuestPrefabPath, QuestPrefabPathLeft };

        const float WidthMin = 0.0015f;   // 太さ 0%   (m)
        const float WidthMid = 0.006f;    // 太さ 50%
        const float WidthMax = 0.03f;     // 太さ 100%
        const float FastWidthFactor = 0.3f;  // 速く動かしたときの太さの倍率（速いほど細くなる）
        const float SpeedAngleFull = 0.12f;
        // PhysBone の角度 (0..1 = 0..180°) が SpeedAngleFull で最も細くなる
        const float ThinnestFactor = 0.03f;  // 「強弱の幅」100% でトリガーを軽く押したときの太さの倍率（設定の太さに対する割合）
        const float PressureRangeDefault = 0.8f; // 「強弱の幅」の初期値: 軽く押すと設定の太さの約 20% まで細くなる
        const float PressureSmoothDefault = 0.25f; // 「強弱のなめらかさ」の初期値（100% = 2 秒なので 0.5 秒）
        const int InkQueue = 3400;           // インクの描画順（鏡など後から描かれる透明物に負けないよう遅めにする）
        const float DotRate = 120f;          // 入り・抜きの点を打つ速さ（個/秒）
        const float DotTime = 0.02f;         // 入り・抜きの点を打つ長さ（秒）。押した・離した位置に粒を置き、丸い端にする
        // インクの粒に入れる色相・彩度・明度の下限。値 v は ColorFloor + (1 - ColorFloor) * v として入れ、シェーダーで戻す。
        // 丸い端（粒のビルボード）の色は Unity がリニアに変換して 8 bit に丸めるため、0 付近の値は目が粗くなり
        // （色相 0.02 の赤橙が真っ赤、0.1 の橙が黄色寄りになる等）、線の本体と端の色がずれる。0 付近を使わないことで防ぐ
        const float ColorFloor = 0.4f;
        static float EncodeInk(float v) => ColorFloor + (1f - ColorFloor) * v;
        const float InkPerMeter = 80f;       // 1m あたりの粒の数（多いほど線がなめらか、粒の上限に早く届く）
        const int MaxParticles = 2500;       // 粒の上限。超えると古い線から消える（PC の Poor 上限が 2500）
        const float GapRate = 60f;           // 透明な区切り粒を出す速さ（個/秒）
        const float GapTime = 0.1f;          // 区切りの長さ（秒）
        const int Fist = 1;                  // グーのジェスチャー番号（トリガーの押し込みが GestureWeight に出るのはグーのときだけ）
        const float PressOn = 0.5f;          // トリガーをこれ以上押し込んだら「押した」
        const float PressOff = 0.3f;         // これより戻したら「離した」（間を空けてばたつきを防ぐ）
        const int UndoSlots = 8;             // 取り消した範囲を覚えておける数（インクのシェーダーの _A1.._B8 と合わせる）
        const float TagMax = 8192f;          // 線の番号の上限（全部消すと 0 に戻る）
        const float TagPerRadian = 2048f;    // 粒の回転 1 ラジアンあたりの番号（回転が 2π を超えないように小さく入れる）
        static readonly Vector3 DesktopTipOffset = new Vector3(0f, 0.04f, 0.35f); // デスクトップのペン先（頭から前へ 35cm）

        // ---- パラメーター名 ----
        const string P_Enable = "Pen/Enable";
        const string P_Clear = "Pen/Clear";
        const string P_DrawInput = "Pen/Draw";  // OSC で外から書く: 左クリック長押し・描く手のトリガー（PenInput ツール）
        const string P_ToolOn = "Pen/ToolOn";   // OSC で外から書く: PenInput ツールが入力を読んでいる。この間はグーで描く予備操作を止める
        const string P_UndoInput = "Pen/Undo";  // OSC で外から書く: 右クリック・ペンを持つ手のグリップ
        const string P_Pressure = "Pen/Pressure";          // OSC で外から書く: トリガーの押し込み (0..1)。マウスは 1
        const string P_PressureWidth = "Pen/PressureWidth"; // 押し込みで太さを変える
        const string P_SpeedWidth = "Pen/SpeedWidth";
        const string P_PressureRange = "Pen/PressureRange"; // 強弱の幅: 軽く押したとき設定の太さから何割細くするか (0..1)
        // 強弱のなめらかさ: 押し込みを変えてから太さが追いつくまでの時間 (0..1 → 0..2 秒)。PenInput ツールが OSC で読んで
        // 送る押し込みをなめらかにする（ツール側で処理するので、アニメーターでは使わない・同期もしない）
        const string P_PressureSmooth = "Pen/PressureSmooth";
        const string P_UseTool = "Pen/Tool";                // 今の線を PenInput ツールで描き始めたか（描き終わりまで変えない）
        const string P_Hue = "Pen/Hue";
        const string P_Sat = "Pen/Saturation";
        const string P_Val = "Pen/Value";
        const string P_Alpha = "Pen/Alpha";
        const string P_Width = "Pen/Width";
        const string P_SpeedPB = "Pen/Speed";            // PhysBone に設定する名前
        const string P_SpeedAngle = P_SpeedPB + "_Angle"; // 実際に届くパラメーター
        const string P_VRMode = "VRMode";                // 1 = VR, 0 = デスクトップ（VRChat 標準）
        const string P_One = "Pen/One";                  // 常に 1（条件なしの遷移と Direct Blend Tree の重みに使う）

        // 取り消し用（同期しない。各クライアントが同期済みのジェスチャーから同じ計算をする）
        const string P_Tag = "Pen/Undo/Tag";     // 最後に描いた線の番号 (float)
        const string P_Top = "Pen/Undo/Top";     // 一番上の隠す範囲より上にある、見えている線の数 (int)
        const string P_Count = "Pen/Undo/Count"; // 使っている隠す範囲の数 (float: Blend Tree でも使うため)
        static string P_From(int i) => $"Pen/Undo/From{i}"; // 隠す範囲 i の最初の番号 (float)
        static string P_To(int i) => $"Pen/Undo/To{i}";     // 隠す範囲 i の最後の番号 (float)
        static string P_Gap(int i) => $"Pen/Undo/Gap{i}";   // 範囲 i-1 と範囲 i の間にある、見えている線の数 (int)

        // 描く手と取り消す手
        class Hand
        {
            public string Name, PrefabPath, QuestPrefabPath;
            public HumanBodyBones Bone;
            public string Draw, DrawWeight, Undo, UndoWeight;
        }
        static readonly Hand RightHand = new Hand
        {
            Name = "Right", PrefabPath = PrefabPath, QuestPrefabPath = QuestPrefabPath, Bone = HumanBodyBones.RightHand,
            Draw = "GestureRight", DrawWeight = "GestureRightWeight", Undo = "GestureLeft", UndoWeight = "GestureLeftWeight",
        };
        static readonly Hand LeftHand = new Hand
        {
            Name = "Left", PrefabPath = PrefabPathLeft, QuestPrefabPath = QuestPrefabPathLeft, Bone = HumanBodyBones.LeftHand,
            Draw = "GestureLeft", DrawWeight = "GestureLeftWeight", Undo = "GestureRight", UndoWeight = "GestureRightWeight",
        };

        // ---- オブジェクトのパス（ルートから） ----
        const string Path_Pen = "Pen";
        const string Path_Body = "Pen/Body";

        // ---- ペンの形 (m) ----
        const float PenLength = 0.14f;      // 全長
        const float PenRadius = 0.0035f;    // 軸の半径（直径 7mm）
        const float RingRadius = 0.0038f;   // 窓の両端の輪
        const float WindowStart = 0.05f;    // 窓の範囲（後ろの端からの距離）
        const float WindowEnd = 0.09f;
        const int PenSides = 20;            // 円周の分割数
        const string Path_Ink = "Pen/Ink";
        const string Path_DesktopTip = "DesktopView/Tip";

        [MenuItem("Tools/PenGimmick/Build Prefab")]
        public static void Build()
        {
            BuildAssets();
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            OpenPreviewScene(prefab);
            Debug.Log($"[PenGimmick] 生成しました: {string.Join(" / ", AllPrefabPaths)}（確認用シーン: {PreviewScenePath}）");
        }

        // アバターを置いたシーンを開いたまま作り直す（確認用シーンを開かない）
        [MenuItem("Tools/PenGimmick/Rebuild (Keep Scene)")]
        public static void BuildAssets()
        {
            foreach (var d in new[] { PrefabDir, AnimDir, ClipDir, TreeDir, MenuDir, IconDir, MatDir, MeshDir }) EnsureFolder(d);

            var shader = Shader.Find("PenGimmick/Ink");
            if (shader == null) throw new Exception("PenGimmick/Ink シェーダーが見つかりません");

            var bodyShader = Shader.Find("PenGimmick/PenBody");
            if (bodyShader == null) throw new Exception("PenGimmick/PenBody シェーダーが見つかりません");

            // 古い版で作った不要なアセットを消す（軽量化前は軸・窓・ペン先が別マテリアルだった）

            var inkMat = new Material(shader);
            // VRChat の中では、トレイルの頂点カラーも粒と同じくリニアに変換されて届く（実機で確認: 戻さないと黄緑が赤になる）。
            // Unity エディタ上（再生中も）だけはトレイルの色が変換されないため、エディタでは線の本体の色がずれて見えるが、実機に合わせる
            inkMat.SetFloat("_VertexLinear", 1);
            inkMat.SetFloat("_ColorFloor", ColorFloor);
            inkMat.SetFloat("_StencilComp", (float)UnityEngine.Rendering.CompareFunction.Always);
            inkMat.SetFloat("_StencilPass", (float)UnityEngine.Rendering.StencilOp.Replace);
            inkMat = SaveMaterial(inkMat, MatDir + "/Ink.mat");
            // 透明物の中でも後ろのほうで描く。ワールドの半透明の鏡（描画順 3000 前後で深度を書く）より後に描かれ、上塗りされない
            inkMat.renderQueue = InkQueue;
            // 粒を丸い点で描く: 線の後に描き、線の印がない所（端の半円）だけ塗る
            var dotMat = new Material(shader);
            dotMat.SetFloat("_Disc", 1);
            dotMat.SetFloat("_ColorFloor", ColorFloor);
            dotMat.SetFloat("_StencilComp", (float)UnityEngine.Rendering.CompareFunction.NotEqual);
            dotMat.SetFloat("_StencilPass", (float)UnityEngine.Rendering.StencilOp.Replace);
            dotMat = SaveMaterial(dotMat, MatDir + "/InkDot.mat");
            dotMat.renderQueue = InkQueue + 1;
            var penMat = new Material(bodyShader);
            penMat.SetFloat("_TipSize", TipScale(WidthMid));
            penMat = SaveMaterial(penMat, MatDir + "/PenBody.mat");
            var penMesh = BuildPenMesh();

            // Quest 版: VRChat が Quest のアバターに許可しているシェーダーだけを使う
            var questInkShader = Shader.Find("VRChat/Mobile/Particles/Alpha Blended");
            var questBodyShader = Shader.Find("VRChat/Mobile/Toon Standard");
            if (questInkShader == null || questBodyShader == null) throw new Exception("VRChat の Mobile シェーダーが見つかりません");
            var questInkMat = SaveMaterial(new Material(questInkShader), MatDir + "/QuestInk.mat");
            questInkMat.renderQueue = InkQueue; // PC 版と同じく鏡より後に描く
            var questPenMat = SaveMaterial(new Material(questBodyShader), MatDir + "/QuestPenBody.mat");

            var colorTrees = BuildColorTrees();
            var questColorTree = BuildQuestColorTree();
            var undoTree = BuildUndoTree();
            var menu = BuildMenu();
            AssetDatabase.SaveAssets(); // メニュー・アイコンをディスクに書いてからプレハブが参照する

            foreach (var hand in new[] { RightHand, LeftHand })
            {
                var controller = BuildController(hand);
                var trees = new List<Motion>(colorTrees) { undoTree };
                var root = BuildHierarchy(hand, false, inkMat, dotMat, penMat, penMesh, controller, trees, menu);
                PrefabUtility.SaveAsPrefabAsset(root, hand.PrefabPath);
                Object.DestroyImmediate(root);
                // Quest 版: アニメーターとメニューは PC 版と共通（同期するパラメーターが同じなので PC と Quest で同じ線が見える）
                root = BuildHierarchy(hand, true, questInkMat, null, questPenMat, penMesh, controller, new List<Motion> { questColorTree }, menu);
                PrefabUtility.SaveAsPrefabAsset(root, hand.QuestPrefabPath);
                Object.DestroyImmediate(root);
            }
            AssetDatabase.SaveAssets();
            // プレハブは参照先（作り直したアニメーター・メニュー）より先に読み込まれることがあり、そのとき Unity は
            // 参照先を「見つからない」と覚えてしまう（ファイルは正しいのに、エディタ上とアップロードでは空になる）。
            // 全部書き終えてから読み込み直す
            foreach (var p in AllPrefabPaths)
                AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate);
            foreach (var hand in new[] { RightHand, LeftHand })
                CheckController(AssetDatabase.LoadAssetAtPath<AnimatorController>($"{AnimDir}/PenFX_{hand.Name}.controller"));
            foreach (var p in AllPrefabPaths)
            {
                // プレハブに保存した参照が切れていないか（切れているとメニューやアニメーターが入らない）
                var saved = AssetDatabase.LoadAssetAtPath<GameObject>(p);
                if (saved.GetComponent<ModularAvatarMenuInstaller>().menuToAppend == null)
                    Debug.LogError($"[PenGimmick] {p} のメニューの参照が空です（生成の不具合）");
                if (saved.GetComponent<ModularAvatarMergeAnimator>().animator == null)
                    Debug.LogError($"[PenGimmick] {p} のアニメーターの参照が空です（生成の不具合）");
                foreach (var mbt in saved.GetComponents<ModularAvatarMergeBlendTree>())
                    if (mbt.Motion == null) Debug.LogError($"[PenGimmick] {p} の Blend Tree の参照が空です（生成の不具合）");
            }
            AssetDatabase.Refresh();
            Debug.Log("[PenGimmick] プレハブとアニメーターを作り直しました: " + string.Join(" / ", AllPrefabPaths));
        }

        // 参照の切れたモーションがないか調べる（取り消しレイヤーは中身なしのステートが正常）
        static void CheckController(AnimatorController c)
        {
            var broken = new List<string>();
            void Walk(Motion m, string where)
            {
                if (!(m is BlendTree bt)) return;
                foreach (var ch in bt.children)
                    if (ch.motion == null) broken.Add($"{where} > {bt.name}");
                    else Walk(ch.motion, where);
            }
            foreach (var layer in c.layers)
                foreach (var s in layer.stateMachine.states)
                {
                    var where = $"{layer.name}/{s.state.name}";
                    if (s.state.motion == null) { if (layer.name != "Pen Undo") broken.Add(where); }
                    else Walk(s.state.motion, where);
                }
            if (broken.Count > 0)
                Debug.LogError($"[PenGimmick] {c.name} に中身のないモーションがあります（生成の不具合）:\n" + string.Join("\n", broken));
        }

        const string PreviewScenePath = DevDir + "/PenPreview.unity";
        const string ReadmePath = Root + "/README.md";
        const string LicensePath = Root + "/LICENSE.txt";

        // アバターに入れるのに必要なものだけを unitypackage にする。
        // プレハブが実際に参照しているアセットをたどるので、使っていない古いクリップや
        // 確認用シーン・生成スクリプトは入らない（MA や VRChat SDK は Packages 側なので同梱しない）。
        [MenuItem("Tools/PenGimmick/Export UnityPackage")]
        public static void ExportPackage()
        {
            if (AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath) == null)
            {
                EditorUtility.DisplayDialog("PenGimmick", "プレハブがありません。先に Tools > PenGimmick > Build Prefab を実行してください。", "OK");
                return;
            }

            var deps = AssetDatabase.GetDependencies(
                Array.FindAll(AllPrefabPaths, p => AssetDatabase.LoadAssetAtPath<GameObject>(p) != null), true);
            var files = new List<string>();
            var outside = new List<string>();
            foreach (var d in deps)
            {
                if (!d.StartsWith("Assets/")) continue;              // Packages 配下（MA・SDK）は含めない
                if (d.EndsWith(".cs")) continue;                     // 念のためスクリプトは除外
                if (d.StartsWith(Root + "/")) files.Add(d);
                else outside.Add(d);
            }
            foreach (var doc in new[] { ReadmePath, LicensePath })
                if (AssetDatabase.LoadAssetAtPath<Object>(doc) != null) files.Add(doc);
            // 左クリック・トリガーを OSC で送るツール（プレハブからは参照されないので個別に入れる）
            if (AssetDatabase.IsValidFolder(ToolDir))
                foreach (var guid in AssetDatabase.FindAssets("", new[] { ToolDir }))
                {
                    var p = AssetDatabase.GUIDToAssetPath(guid);
                    if (!AssetDatabase.IsValidFolder(p)) files.Add(p);
                }
            files.Sort(StringComparer.Ordinal);

            if (outside.Count > 0 && !EditorUtility.DisplayDialog("PenGimmick",
                    $"{Root} の外のアセットを参照しています。これらも含めますか？\n\n" + string.Join("\n", outside),
                    "含める", "中止"))
                return;
            files.AddRange(outside);

            var defaultDir = Path.GetDirectoryName(Application.dataPath);
            var path = EditorUtility.SaveFilePanel("PenGimmick を書き出す", defaultDir, "PenGimmick.unitypackage", "unitypackage");
            if (string.IsNullOrEmpty(path)) return;

            AssetDatabase.SaveAssets();
            AssetDatabase.ExportPackage(files.ToArray(), path, ExportPackageOptions.Default);
            Debug.Log($"[PenGimmick] 書き出しました: {path}（{files.Count} 件）\n" + string.Join("\n", files));
            EditorUtility.RevealInFinder(path);
        }

        // 確認用シーンにプレハブを置く。本体は普段非表示なので、このシーンでは表示にしておく
        static void OpenPreviewScene(GameObject prefab)
        {
            if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            var scene = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects,
                UnityEditor.SceneManagement.NewSceneMode.Single);

            var inst = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            inst.transform.position = new Vector3(0, 1, 0);
            var pen = inst.transform.Find(Path_Pen);
            pen.localRotation = Quaternion.Euler(0, 90, 0); // 横向きにして側面が見えるように
            inst.transform.Find(Path_Body).gameObject.SetActive(true);

            UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene, PreviewScenePath);
            Selection.activeGameObject = pen.gameObject;
            SceneView.lastActiveSceneView?.FrameSelected();
            EditorGUIUtility.PingObject(prefab);
        }

        // =====================================================================
        // ヒエラルキー
        // =====================================================================
        static GameObject BuildHierarchy(Hand hand, bool quest, Material inkMat, Material dotMat, Material penMat, Mesh penMesh,
            AnimatorController controller, List<Motion> sharedTrees, VRCExpressionsMenu menu)
        {
            var root = new GameObject("PenGimmick" + (quest ? "_Quest" : "") + (hand == LeftHand ? "_Left" : ""));

            // --- Modular Avatar ---
            var merge = root.AddComponent<ModularAvatarMergeAnimator>();
            merge.animator = controller;
            merge.layerType = VRC.SDK3.Avatars.Components.VRCAvatarDescriptor.AnimLayerType.FX;
            merge.pathMode = MergeAnimatorPathMode.Relative;
            merge.matchAvatarWriteDefaults = true; // どの状態も自分のレイヤーの値を全部書くので WD はどちらでも動く
            merge.deleteAttachedAnimator = true;

            // 色相・彩度・明度・透明度と取り消し用の値は MA の共有 Direct Blend Tree レイヤーに入れる（レイヤーを増やさない）
            foreach (var tree in sharedTrees)
            {
                var mbt = root.AddComponent<ModularAvatarMergeBlendTree>();
                mbt.Motion = tree;
                mbt.PathMode = MergeAnimatorPathMode.Relative;
            }

            var installer = root.AddComponent<ModularAvatarMenuInstaller>();
            installer.menuToAppend = menu;

            var mp = root.AddComponent<ModularAvatarParameters>();
            mp.parameters = new List<ParameterConfig>
            {
                Param(P_Enable, ParameterSyncType.Bool, 0, false),
                Param(P_Clear, ParameterSyncType.Bool, 0, false),
                Param(P_DrawInput, ParameterSyncType.Bool, 0, false),
                Param(P_ToolOn, ParameterSyncType.Bool, 0, false),
                Param(P_UndoInput, ParameterSyncType.Bool, 0, false),
                Param(P_Pressure, ParameterSyncType.Float, 1f, false),
                Param(P_PressureWidth, ParameterSyncType.Bool, 1, true),
                Param(P_SpeedWidth, ParameterSyncType.Bool, 0, true),
                Param(P_PressureRange, ParameterSyncType.Float, PressureRangeDefault, true),
                LocalOnly(Param(P_PressureSmooth, ParameterSyncType.Float, PressureSmoothDefault, true)), // メニューに出すが同期しない
                Param(P_Hue, ParameterSyncType.Float, 0f, true),
                Param(P_Sat, ParameterSyncType.Float, 0f, true),
                Param(P_Val, ParameterSyncType.Float, 1f, true),
                Param(P_Alpha, ParameterSyncType.Float, 1f, true),
                Param(P_Width, ParameterSyncType.Float, 0.5f, true),
                // PhysBone の値は各クライアントで計算されるので同期しない
                new ParameterConfig { nameOrPrefix = P_SpeedPB, isPrefix = true, syncType = ParameterSyncType.NotSynced },
                // 取り消しの計算は同期済みのジェスチャーから各クライアントで行うので同期しない
                new ParameterConfig { nameOrPrefix = "Pen/Undo/", isPrefix = true, syncType = ParameterSyncType.NotSynced },
                new ParameterConfig { nameOrPrefix = P_One, syncType = ParameterSyncType.NotSynced, defaultValue = 1f, hasExplicitDefaultValue = true },
                // 描き始めに同期済みの Pen/Draw から各クライアントで写すので同期しない
                new ParameterConfig { nameOrPrefix = P_UseTool, syncType = ParameterSyncType.NotSynced },
            };

            // --- ペン本体（持つ手に付く。シーン上で手の位置に動かせばその位置で固定される） ---
            var pen = new GameObject("Pen");
            pen.transform.SetParent(root.transform, false);
            var proxy = pen.AddComponent<ModularAvatarBoneProxy>();
            proxy.boneReference = hand.Bone;
            proxy.attachmentMode = BoneProxyAttachmentMode.AsChildKeepWorldPose;

            // --- デスクトップ用のペン先（頭の位置・アバターの正面向きに付く） ---
            var view = new GameObject("DesktopView");
            view.transform.SetParent(root.transform, false);
            var viewProxy = view.AddComponent<ModularAvatarBoneProxy>();
            viewProxy.boneReference = HumanBodyBones.Head;
            viewProxy.attachmentMode = BoneProxyAttachmentMode.AsChildKeepRotation;
            var viewTip = new GameObject("Tip");
            viewTip.transform.SetParent(view.transform, false);
            viewTip.transform.localPosition = DesktopTipOffset;

            // ペンは +Z 方向が先端。原点が後ろの端、Z=PenLength がペン先
            const float tipZ = PenLength;

            // 軸・輪・中央の窓・ペン先の球を 1 メッシュ 1 マテリアルで描く（マテリアルスロット 1）
            var body = new GameObject("Body");
            body.transform.SetParent(pen.transform, false);
            body.AddComponent<MeshFilter>().sharedMesh = penMesh;
            var bodyRenderer = body.AddComponent<MeshRenderer>();
            bodyRenderer.sharedMaterial = penMat;
            bodyRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            body.SetActive(false);

            // --- インク ---
            var ink = new GameObject("Ink");
            ink.transform.SetParent(pen.transform, false);
            ink.transform.localPosition = new Vector3(0, 0, tipZ);
            SetupParticles(ink.AddComponent<ParticleSystem>(), quest, inkMat, dotMat);

            // デスクトップのときだけ有効にして、インクを視線の先へ移す（アニメーターで IsActive を切り替える）
            var follow = ink.AddComponent<VRCParentConstraint>();
            follow.Sources.Add(new VRCConstraintSource(viewTip.transform, 1f, Vector3.zero, Vector3.zero));
            follow.Locked = true;
            follow.IsActive = false;

            // --- 速さセンサー（ペン軸方向に伸びる PhysBone。横に動かすと遅れて傾く）。インクと一緒に動く ---
            var speedRoot = new GameObject("SpeedSensor");
            speedRoot.transform.SetParent(ink.transform, false);
            var speedEnd = new GameObject("End");
            speedEnd.transform.SetParent(speedRoot.transform, false);
            speedEnd.transform.localPosition = new Vector3(0, 0, 0.06f);
            SetupPhysBone(speedRoot.AddComponent<VRCPhysBone>(), speedRoot.transform);

            return root;
        }

        static float TipScale(float width) => Mathf.Max(width, 0.005f);

        static ParameterConfig Param(string name, ParameterSyncType type, float def, bool saved) => new ParameterConfig
        {
            nameOrPrefix = name,
            syncType = type,
            defaultValue = def,
            hasExplicitDefaultValue = true,
            saved = saved,
        };

        static ParameterConfig LocalOnly(ParameterConfig p) { p.localOnly = true; return p; }

        static void SetupParticles(ParticleSystem ps, bool quest, Material inkMat, Material dotMat)
        {
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            var main = ps.main;
            main.duration = 1f;
            main.loop = true;
            main.playOnAwake = true;
            main.startLifetime = 10000f;
            main.startSpeed = 0f;
            main.startSize = WidthMid;
            main.startRotation = 0f; // 線の番号 / TagPerRadian を入れる（リボンのトレイルは回転を使わない）
            // PC 版は (色相, 彩度, 明度, 透明度) を下限つきで、Quest 版は RGB（色相 0・彩度 0・明度 1 = 白）を入れる
            main.startColor = new ParticleSystem.MinMaxGradient(quest
                ? new Color(1f, 1f, 1f, 0f)
                : new Color(EncodeInk(0f), EncodeInk(0f), EncodeInk(1f), 0f));
            main.gravityModifier = 0f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.scalingMode = ParticleSystemScalingMode.Hierarchy;
            main.maxParticles = MaxParticles;
            main.ringBufferMode = ParticleSystemRingBufferMode.PauseUntilReplaced;
            main.emitterVelocityMode = ParticleSystemEmitterVelocityMode.Transform;
            main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;

            var emission = ps.emission;
            emission.enabled = true;
            emission.rateOverTime = 0f;
            emission.rateOverDistance = 0f;

            var shape = ps.shape;
            shape.enabled = false;

            var trails = ps.trails;
            trails.enabled = true;
            trails.mode = ParticleSystemTrailMode.Ribbon;
            trails.ribbonCount = 1;
            trails.inheritParticleColor = true;
            trails.colorOverTrail = Color.white;
            trails.sizeAffectsWidth = true;
            trails.widthOverTrail = 1f;
            trails.textureMode = ParticleSystemTrailTextureMode.Stretch;
            trails.attachRibbonsToTransform = false;
            trails.worldSpace = true;
            trails.generateLightingData = false;

            var r = ps.GetComponent<ParticleSystemRenderer>();
            // 粒は丸い点（直径 = 粒の大きさ = 線の太さ）、トレイルは線。点は線からはみ出す端と角だけに見える
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.alignment = ParticleSystemRenderSpace.View;
            r.sortMode = ParticleSystemSortMode.None;
            r.minParticleSize = 0f;
            r.maxParticleSize = 10f;
            r.sharedMaterial = dotMat;
            r.trailMaterial = inkMat;
            // 粒にも線の番号（回転）を渡し、取り消した線の点も消す。点は丸いので回転しても見た目は同じ
            r.SetActiveVertexStreams(new List<ParticleSystemVertexStream>
            {
                ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Color,
                ParticleSystemVertexStream.UV, ParticleSystemVertexStream.Rotation,
            });
            // 粒の回転（線の番号）をトレイルの頂点に渡す: TEXCOORD0 = (UV.x, UV.y, 回転)
            r.SetActiveTrailVertexStreams(new List<ParticleSystemVertexStream>
            {
                ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Color,
                ParticleSystemVertexStream.UV, ParticleSystemVertexStream.Rotation,
            });
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            if (quest)
            {
                // Quest 版: 粒（丸い点）は描かず線だけ。ステンシルが使えないので、点を描くと線の上に重なり
                // 半透明のとき数珠のようにまだらになる。線の端は四角くなる
                r.renderMode = ParticleSystemRenderMode.None;
                r.sharedMaterial = null;
                r.SetActiveTrailVertexStreams(new List<ParticleSystemVertexStream>
                {
                    ParticleSystemVertexStream.Position, ParticleSystemVertexStream.Color, ParticleSystemVertexStream.UV,
                });
            }
        }

        static void SetupPhysBone(VRCPhysBone pb, Transform rootTransform)
        {
            // フィールド名が SDK の版で変わっても壊れないよう、リフレクションで設定する
            Set(pb, "rootTransform", rootTransform);
            Set(pb, "integrationType", "Simplified");
            Set(pb, "pull", 0.15f);
            Set(pb, "spring", 0f);
            Set(pb, "stiffness", 0f);
            Set(pb, "gravity", 0f);
            Set(pb, "immobile", 0f);
            Set(pb, "allowCollision", "False");
            Set(pb, "allowGrabbing", "False");
            Set(pb, "allowPosing", "False");
            Set(pb, "parameter", P_SpeedPB);
        }

        static void Set(object target, string field, object value)
        {
            var f = target.GetType().GetField(field, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) { Debug.LogWarning($"[PenGimmick] PhysBone に {field} がありません（無視します）"); return; }
            try
            {
                if (f.FieldType.IsEnum && value is string s) value = Enum.Parse(f.FieldType, s);
                else if (f.FieldType == typeof(bool) && value is string b) value = b == "True";
                f.SetValue(target, value);
            }
            catch (Exception e) { Debug.LogWarning($"[PenGimmick] PhysBone.{field} を設定できません: {e.Message}"); }
        }

        // =====================================================================
        // アニメーター
        // =====================================================================
        static AnimatorController BuildController(Hand hand)
        {
            var path = $"{AnimDir}/PenFX_{hand.Name}.controller";
            AssetDatabase.DeleteAsset(path);
            var c = AnimatorController.CreateAnimatorControllerAtPath(path);

            c.AddParameter(new AnimatorControllerParameter { name = P_Enable, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_Clear, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_DrawInput, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_ToolOn, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_UndoInput, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_Pressure, type = AnimatorControllerParameterType.Float, defaultFloat = 1f });
            c.AddParameter(new AnimatorControllerParameter { name = P_PressureWidth, type = AnimatorControllerParameterType.Bool, defaultBool = true });
            c.AddParameter(new AnimatorControllerParameter { name = P_One, type = AnimatorControllerParameterType.Float, defaultFloat = 1f });
            c.AddParameter(new AnimatorControllerParameter { name = P_VRMode, type = AnimatorControllerParameterType.Int });
            foreach (var g in new[] { "GestureLeft", "GestureRight" })
            {
                c.AddParameter(new AnimatorControllerParameter { name = g, type = AnimatorControllerParameterType.Int });
                c.AddParameter(new AnimatorControllerParameter { name = g + "Weight", type = AnimatorControllerParameterType.Float });
            }
            c.AddParameter(new AnimatorControllerParameter { name = P_Tag, type = AnimatorControllerParameterType.Float });
            c.AddParameter(new AnimatorControllerParameter { name = P_Top, type = AnimatorControllerParameterType.Int });
            c.AddParameter(new AnimatorControllerParameter { name = P_Count, type = AnimatorControllerParameterType.Float });
            for (int i = 1; i <= UndoSlots; i++)
            {
                c.AddParameter(new AnimatorControllerParameter { name = P_From(i), type = AnimatorControllerParameterType.Float });
                c.AddParameter(new AnimatorControllerParameter { name = P_To(i), type = AnimatorControllerParameterType.Float });
                c.AddParameter(new AnimatorControllerParameter { name = P_Gap(i), type = AnimatorControllerParameterType.Int });
            }
            c.AddParameter(new AnimatorControllerParameter { name = P_SpeedWidth, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_PressureRange, type = AnimatorControllerParameterType.Float, defaultFloat = PressureRangeDefault });
            c.AddParameter(new AnimatorControllerParameter { name = P_UseTool, type = AnimatorControllerParameterType.Bool });
            c.AddParameter(new AnimatorControllerParameter { name = P_Hue, type = AnimatorControllerParameterType.Float, defaultFloat = 0f });
            c.AddParameter(new AnimatorControllerParameter { name = P_Sat, type = AnimatorControllerParameterType.Float, defaultFloat = 0f });
            c.AddParameter(new AnimatorControllerParameter { name = P_Val, type = AnimatorControllerParameterType.Float, defaultFloat = 1f });
            c.AddParameter(new AnimatorControllerParameter { name = P_Alpha, type = AnimatorControllerParameterType.Float, defaultFloat = 1f });
            c.AddParameter(new AnimatorControllerParameter { name = P_Width, type = AnimatorControllerParameterType.Float, defaultFloat = 0.5f });
            c.AddParameter(new AnimatorControllerParameter { name = P_SpeedAngle, type = AnimatorControllerParameterType.Float });

            // 色相・彩度・明度・透明度と取り消し用の値は BuildColorTrees / BuildUndoTree で作り、MA Merge Blend Tree で共有レイヤーに入れる
            var clear = ToggleLayer(c, "Pen Clear", P_Clear, new[] { Path_Ink }, activeWhenTrue: false);
            // 全部消したら線の番号と隠す範囲も最初に戻す
            Driver(FindState(clear, "True"), SetP(P_Tag, 0), SetP(P_Top, 0), SetP(P_Count, 0));
            var layers = new List<AnimatorControllerLayer>
            {
                WidthLayer(c, hand),
                DrawLayer(c, hand),
                UndoLayer(c, hand),
                DesktopLayer(c),
                ToggleLayer(c, "Pen Enable", P_Enable, new[] { Path_Body }, activeWhenTrue: true),
                clear,
            };
            var unusedBase = c.layers[0].stateMachine; // 自動で作られる Base Layer は使わない
            c.layers = layers.ToArray();
            if (unusedBase != null) Object.DestroyImmediate(unusedBase, true);
            EditorUtility.SetDirty(c);
            return c;
        }

        static AnimatorControllerLayer NewLayer(AnimatorController c, string name)
        {
            var sm = new AnimatorStateMachine { name = name, hideFlags = HideFlags.HideInHierarchy };
            AssetDatabase.AddObjectToAsset(sm, c);
            return new AnimatorControllerLayer { name = name, defaultWeight = 1f, stateMachine = sm };
        }

        static AnimatorState AddState(AnimatorStateMachine sm, string name, Motion motion, Vector2 pos)
        {
            var s = sm.AddState(name, pos);
            s.motion = motion;
            s.writeDefaultValues = false;
            return s;
        }

        // container が null のときはアセットに入れない（呼び出し側で保存する）
        static BlendTree Tree1D(Object container, string name, string param, params (Motion m, float t)[] children)
        {
            var t = new BlendTree { name = name, blendType = BlendTreeType.Simple1D, blendParameter = param, useAutomaticThresholds = false };
            if (container != null) { t.hideFlags = HideFlags.HideInHierarchy; AssetDatabase.AddObjectToAsset(t, container); }
            foreach (var ch in children) t.AddChild(ch.m, ch.t);
            return t;
        }

        // 色相・彩度・明度・透明度の 1D Blend Tree を 4 つ作る。
        // MA Merge Blend Tree がアバター全体で 1 つの Direct Blend Tree レイヤーにまとめるので、レイヤー数が増えない
        static BlendTree[] BuildColorTrees()
        {
            // 古い版のクリップを消す
            foreach (var n in new[] { "Pen Hue", "Pen Saturation", "Pen Value", "Pen Alpha" })
                foreach (var v in new[] { "0", "1" }) AssetDatabase.DeleteAsset($"{ClipDir}/{n}_{v}.anim");

            BlendTree Channel(string name, string param, string channel, string matProp)
            {
                Motion Clip(float v)
                {
                    var bs = new List<Bind> { B(Path_Body, typeof(MeshRenderer), $"material.{matProp}", v) };
                    // 透明度だけはインクに直接書かない（区切り粒の透明と一緒に Draw レイヤーで扱う）
                    if (channel != null) bs.Add(B(Path_Ink, typeof(ParticleSystem), $"InitialModule.startColor.maxColor.{channel}", EncodeInk(v)));
                    return SaveClip($"Color_{name}_{v:0}", 0, bs.ToArray());
                }
                var tree = Tree1D(null, "Pen " + name, param, (Clip(0), 0f), (Clip(1), 1f));
                var path = $"{TreeDir}/Color_{name}.asset";
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.CreateAsset(tree, path);
                return tree;
            }

            return new[]
            {
                Channel("Hue", P_Hue, "r", "_Hue"),
                Channel("Saturation", P_Sat, "g", "_Sat"),
                Channel("Value", P_Val, "b", "_Val"),
                Channel("Alpha", P_Alpha, null, "_Alpha"),
            };
        }

        // Quest 版の色: 色相・彩度・明度から RGB を作り、インクの粒の色とペン本体の色に入れる。
        // HSV → RGB は  RGB = 明度 × lerp(白, 色相の純色, 彩度)  で、それぞれ 1D Blend Tree の線形補間になる:
        //   明度の木 [0: 黒, 1: 彩度の木 [0: 白, 1: 色相の木 [赤, 黄, 緑, 水色, 青, 紫, 赤]]]
        // 色相の純色は 60° ごとに RGB のどれかが 0→1 / 1→0 に直線で変わるので、7 点の補間で正確に一致する。
        // 透明度は Draw レイヤーが粒に入れる（PC 版と同じ）。ペン本体は不透明なので透明度は表示しない
        static BlendTree BuildQuestColorTree()
        {
            Motion Clip(string n, Color c) => SaveClip($"QuestColor_{n}", 0,
                B(Path_Ink, typeof(ParticleSystem), "InitialModule.startColor.maxColor.r", c.r),
                B(Path_Ink, typeof(ParticleSystem), "InitialModule.startColor.maxColor.g", c.g),
                B(Path_Ink, typeof(ParticleSystem), "InitialModule.startColor.maxColor.b", c.b),
                B(Path_Body, typeof(MeshRenderer), "material._Color.r", c.r),
                B(Path_Body, typeof(MeshRenderer), "material._Color.g", c.g),
                B(Path_Body, typeof(MeshRenderer), "material._Color.b", c.b));

            var hues = new[] { ("Red", Color.red), ("Yellow", new Color(1, 1, 0)), ("Green", Color.green), ("Cyan", new Color(0, 1, 1)),
                               ("Blue", Color.blue), ("Magenta", new Color(1, 0, 1)), ("Red", Color.red) };
            var hueChildren = new (Motion, float)[hues.Length];
            for (int i = 0; i < hues.Length; i++) hueChildren[i] = (Clip(hues[i].Item1, hues[i].Item2), i / 6f);

            var hue = Tree1D(null, "Pen Quest Hue", P_Hue, hueChildren);
            var sat = Tree1D(null, "Pen Quest Saturation", P_Sat, (Clip("White", Color.white), 0f), (hue, 1f));
            var val = Tree1D(null, "Pen Quest Color", P_Val, (Clip("Black", Color.black), 0f), (sat, 1f));

            var path = $"{TreeDir}/QuestColor.asset";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(val, path);
            foreach (var t in new[] { sat, hue }) { t.hideFlags = HideFlags.HideInHierarchy; AssetDatabase.AddObjectToAsset(t, path); }
            return val;
        }

        // 太さ = 設定の太さ × 速さの倍率（速さで太さ ON）× 押し込みの倍率（押し込みで太さ ON）。
        // 押し込みは、PenInput ツールで描いているとき（Pen/Draw）は Pen/Pressure（トリガーの値）、
        // ジェスチャーで描いているときは描く手の GestureWeight（グーのときのトリガーの値）を使う。
        // ペン先の球は倍率をかけず、設定の太さを表示する。
        static AnimatorControllerLayer WidthLayer(AnimatorController c, Hand hand)
        {
            var layer = NewLayer(c, "Pen Width");
            var sm = layer.stateMachine;

            var trees = new Dictionary<float, BlendTree>();
            BlendTree WidthTree(string suffix, float factor)
            {
                if (trees.TryGetValue(factor, out var cached)) return cached;
                Motion Clip(string n, float w) => SaveClip($"Pen Width_{n}{suffix}", 0,
                    B(Path_Ink, typeof(ParticleSystem), "InitialModule.startSize.scalar", w * factor),
                    B(Path_Body, typeof(MeshRenderer), "material._TipSize", TipScale(w)));
                var t = Tree1D(c, "Width" + suffix, P_Width,
                    (Clip("Min", WidthMin), 0f), (Clip("Mid", WidthMid), 0.5f), (Clip("Max", WidthMax), 1f));
                trees[factor] = t;
                return t;
            }

            var normal = WidthTree("", 1f);
            var fast = WidthTree("_Fast", FastWidthFactor);
            // 軽く押したときの太さは「設定の太さ × (1 − 強弱の幅)」。太さの設定によらず同じ割合で細くなる
            var light = Tree1D(c, "Width Light", P_PressureRange,
                (normal, 0f), (WidthTree("_Thinnest", ThinnestFactor), 1f));
            var lightFast = Tree1D(c, "Width Light Fast", P_PressureRange,
                (fast, 0f), (WidthTree("_ThinnestFast", ThinnestFactor * FastWidthFactor), 1f));

            BlendTree BySpeed(string name, Motion slow, Motion quick) =>
                Tree1D(c, name, P_SpeedAngle, (slow, 0f), (quick, SpeedAngleFull));
            BlendTree ByPress(string name, string param, Motion soft, Motion hard) =>
                Tree1D(c, name, param, (soft, 0f), (hard, 1f));

            var states = new (string name, Motion motion, bool speed, bool press, bool osc)[]
            {
                ("Normal", normal, false, false, false),
                ("By Speed", BySpeed("Width By Speed", normal, fast), true, false, false),
                ("By Pressure (Tool)", ByPress("Width By Pressure", P_Pressure, light, normal), false, true, true),
                ("By Pressure (Gesture)", ByPress("Width By Gesture Weight", hand.DrawWeight, light, normal), false, true, false),
                ("By Speed+Pressure (Tool)", BySpeed("Width By Speed+Pressure",
                    ByPress("Width By Pressure Slow", P_Pressure, light, normal),
                    ByPress("Width By Pressure Fast", P_Pressure, lightFast, fast)), true, true, true),
                ("By Speed+Pressure (Gesture)", BySpeed("Width By Speed+Gesture Weight",
                    ByPress("Width By Gesture Weight Slow", hand.DrawWeight, light, normal),
                    ByPress("Width By Gesture Weight Fast", hand.DrawWeight, lightFast, fast)), true, true, false),
            };

            AnimatorState first = null;
            for (int i = 0; i < states.Length; i++)
            {
                var st = states[i];
                var state = AddState(sm, st.name, st.motion, new Vector2(300, 50 + 90 * i));
                if (first == null) first = state;
                var t = sm.AddAnyStateTransition(state);
                t.hasExitTime = false; t.hasFixedDuration = true; t.duration = 0; t.canTransitionToSelf = false;
                t.AddCondition(st.speed ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot, 0, P_SpeedWidth);
                t.AddCondition(st.press ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot, 0, P_PressureWidth);
                // ツールかジェスチャーかは描き始めに決めた Pen/Tool で選ぶ。Pen/Draw で選ぶと、離した瞬間に
                // ジェスチャー側の太さへ切り替わり、線の終わりだけ太くなっていた
                if (st.press) t.AddCondition(st.osc ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot, 0, P_UseTool);
            }
            sm.defaultState = first;
            return layer;
        }

        // 描画: Off → 始めの区切り → 描画中 → 終わりの区切り → Off
        static AnimatorControllerLayer DrawLayer(AnimatorController c, Hand hand)
        {
            var layer = NewLayer(c, "Pen Draw");
            var sm = layer.stateMachine;

            AnimationClip Emit(string n, float len, float perTime, float perMeter, float alpha) => SaveClip("Pen Draw_" + n, len,
                B(Path_Ink, typeof(ParticleSystem), "EmissionModule.rateOverTime.scalar", perTime),
                B(Path_Ink, typeof(ParticleSystem), "EmissionModule.rateOverDistance.scalar", perMeter),
                B(Path_Ink, typeof(ParticleSystem), "InitialModule.startColor.maxColor.a", alpha));

            var off = Emit("Off", 0, 0, 0, 0);
            var gap = Emit("Gap", GapTime, GapRate, 0, 0);
            var drawTree = Tree1D(c, "Drawing", P_Alpha,
                (Emit("Alpha0", 0, 0, InkPerMeter, 0), 0f),
                (Emit("Alpha1", 0, 0, InkPerMeter, 1), 1f));
            // 押した・離したその位置に粒を置く（距離で出す粒だけだと、動き出してから最初の粒が出るので入りが欠ける）。
            // 粒は丸い点で描かれるので、線の端が丸くなり、動かさずに押せば丸い点が打てる
            var dotTree = Tree1D(c, "Dot", P_Alpha,
                (Emit("Dot0", DotTime, DotRate, InkPerMeter, 0), 0f),
                (Emit("Dot1", DotTime, DotRate, InkPerMeter, 1), 1f));

            var sOff = AddState(sm, "Off", off, new Vector2(300, 0));
            var sStart = AddState(sm, "Start Gap", gap, new Vector2(550, 80));
            var sStartDot = AddState(sm, "Start Dot", dotTree, new Vector2(550, 160));
            var sDraw = AddState(sm, "Drawing", drawTree, new Vector2(300, 240));
            var sEndDot = AddState(sm, "End Dot", dotTree, new Vector2(50, 160));
            var sEnd = AddState(sm, "End Gap", gap, new Vector2(50, 80));
            sm.defaultState = sOff;

            // 描き始め: ペン表示中に、描く手がグーでトリガーを押し込んだ（デスクトップはグーだけで描く）
            // OSC（PenInput ツール）からの「描く」か、ジェスチャー（ツールなしでも使える予備）
            var osc = Instant(sOff, sStart);
            osc.AddCondition(AnimatorConditionMode.If, 0, P_Enable);
            osc.AddCondition(AnimatorConditionMode.If, 0, P_DrawInput);
            foreach (var t in Pressed(sOff, sStart, hand.Draw, hand.DrawWeight))
                t.AddCondition(AnimatorConditionMode.If, 0, P_Enable);
            // 新しい線の番号を振る（この線から上は見えている線が 1 本増える）
            // あわせて、この線をツールで描くか（Pen/Draw）を覚える。描き終わりまで太さの計算方法を変えないため
            Driver(sStart, AddP(P_Tag, 1), AddP(P_Top, 1), CopyP(P_UseTool, P_DrawInput));

            Exit(sStart, sStartDot);
            Exit(sStartDot, sDraw);

            // 描き終わり: 非表示にした・グーをやめた・トリガーを戻した
            Instant(sDraw, sEnd).AddCondition(AnimatorConditionMode.IfNot, 0, P_Enable);
            Released(sDraw, sEndDot, hand.Draw, hand.DrawWeight, P_DrawInput);

            Exit(sEndDot, sEnd);
            Exit(sEnd, sOff);
            return layer;
        }

        // 「押した」: VR はグーかつトリガー PressOn 以上、デスクトップはグー
        static AnimatorStateTransition[] Pressed(AnimatorState from, AnimatorState to, string gesture, string weight)
        {
            var vr = Instant(from, to);
            vr.AddCondition(AnimatorConditionMode.Equals, 1, P_VRMode);
            vr.AddCondition(AnimatorConditionMode.IfNot, 0, P_ToolOn); // ツール使用中はグリップ＋トリガー（グー）で描かない
            vr.AddCondition(AnimatorConditionMode.Equals, Fist, gesture);
            vr.AddCondition(AnimatorConditionMode.Greater, PressOn, weight);
            var desktop = Instant(from, to);
            desktop.AddCondition(AnimatorConditionMode.NotEqual, 1, P_VRMode);
            desktop.AddCondition(AnimatorConditionMode.IfNot, 0, P_ToolOn);
            desktop.AddCondition(AnimatorConditionMode.Equals, Fist, gesture);
            return new[] { vr, desktop };
        }

        // 「離した」: OSC の入力がオフで、かつ グーでなくなった または VR でトリガーを PressOff より戻した
        static void Released(AnimatorState from, AnimatorState to, string gesture, string weight, string oscInput)
        {
            var t = Instant(from, to);
            t.AddCondition(AnimatorConditionMode.IfNot, 0, oscInput);
            t.AddCondition(AnimatorConditionMode.NotEqual, Fist, gesture);
            t = Instant(from, to);
            t.AddCondition(AnimatorConditionMode.IfNot, 0, oscInput);
            t.AddCondition(AnimatorConditionMode.Equals, 1, P_VRMode);
            t.AddCondition(AnimatorConditionMode.Less, PressOff, weight);
        }

        // 取り消し: 反対の手で押すたびに、見えている一番新しい線を 1 本隠す。
        //
        // 線には描いた順に番号 1, 2, 3... を振る（番号は使い回さない）。隠した線は番号の範囲 [From_i, To_i] で覚え、
        // 範囲は古い順に 1..Count。Gap_i は範囲 i-1（i=1 なら最初）と範囲 i の間の見えている線の数、
        // Top は一番上の範囲より新しい見えている線の数。アニメーターは「定数との比較」と「足す・写す」しか
        // できないので、範囲の端の番号を比べる代わりに、間にある線の数を数えて範囲をつなげる。
        //  - Top >= 2（または範囲なし）: 一番新しい線 (Tag) だけの範囲を新しく作る
        //  - Top == 1: その線は一番上の範囲のすぐ上なので、範囲を上に 1 つ伸ばす
        //  - Top == 0: 一番上の範囲のすぐ下の線を隠す。範囲を下に 1 つ伸ばし、間の線がなくなったら下の範囲とつなげる
        // 範囲を使い切ったとき（Count == UndoSlots で新しい範囲が要る）は何もしない。全部消すと元に戻る。
        static AnimatorControllerLayer UndoLayer(AnimatorController c, Hand hand)
        {
            var layer = NewLayer(c, "Pen Undo");
            var sm = layer.stateMachine;
            var sIdle = AddState(sm, "Idle", null, new Vector2(300, 0));
            var sPress = AddState(sm, "Pressed", null, new Vector2(300, 120));
            var sHold = AddState(sm, "Hold", null, new Vector2(300, 600));
            sm.defaultState = sIdle;

            // 描いている途中（描く手がグー）は取り消さない
            var osc = Instant(sIdle, sPress);
            osc.AddCondition(AnimatorConditionMode.If, 0, P_Enable);
            osc.AddCondition(AnimatorConditionMode.If, 0, P_UndoInput);
            osc.AddCondition(AnimatorConditionMode.IfNot, 0, P_DrawInput);
            foreach (var t in Pressed(sIdle, sPress, hand.Undo, hand.UndoWeight))
            {
                t.AddCondition(AnimatorConditionMode.If, 0, P_Enable);
                t.AddCondition(AnimatorConditionMode.NotEqual, Fist, hand.Draw);
            }

            int col = 0;
            AnimatorState Case(string name, Action<AnimatorStateTransition> cond, params VRC_AvatarParameterDriver.Parameter[] ops)
            {
                var s = AddState(sm, name, null, new Vector2(-300 + 220 * (col % 8), 240 + 120 * (col / 8)));
                col++;
                cond(Instant(sPress, s));
                Driver(s, ops);
                Always(s, sHold);
                return s;
            }

            for (int k = 0; k < UndoSlots; k++)
            {
                int n = k + 1;
                Case($"New {n}", t => { CountIs(t, k); t.AddCondition(AnimatorConditionMode.Greater, k == 0 ? 0 : 1, P_Top); },
                    SetP(P_Count, n), CopyP(P_From(n), P_Tag), CopyP(P_To(n), P_Tag),
                    CopyP(P_Gap(n), P_Top), AddP(P_Gap(n), -1), SetP(P_Top, 0));
            }
            for (int k = 1; k <= UndoSlots; k++)
            {
                int kk = k;
                Case($"Extend {k}", t => { CountIs(t, kk); t.AddCondition(AnimatorConditionMode.Equals, 1, P_Top); },
                    CopyP(P_To(k), P_Tag), SetP(P_Top, 0));
                Case($"Shrink {k}", t =>
                    {
                        CountIs(t, kk);
                        t.AddCondition(AnimatorConditionMode.Equals, 0, P_Top);
                        t.AddCondition(AnimatorConditionMode.Greater, kk == 1 ? 0 : 1, P_Gap(kk));
                    },
                    AddP(P_From(k), -1), AddP(P_Gap(k), -1));
                if (k >= 2)
                    Case($"Join {k}", t =>
                        {
                            CountIs(t, kk);
                            t.AddCondition(AnimatorConditionMode.Equals, 0, P_Top);
                            t.AddCondition(AnimatorConditionMode.Equals, 1, P_Gap(kk));
                        },
                        CopyP(P_To(k - 1), P_To(k)), SetP(P_Count, k - 1), SetP(P_Gap(k), 0));
            }
            Always(sPress, sHold); // どれにも当てはまらない（取り消すものがない・範囲を使い切った）

            Released(sHold, sIdle, hand.Undo, hand.UndoWeight, P_UndoInput);
            return layer;
        }

        // デスクトップでは手が動かないので、インクを視線の先 (DesktopView/Tip) に付ける。
        // VR ではコンストレイントを切り、インクの位置をペン先に戻す（起動直後に一瞬デスクトップ扱いになっても戻るように）
        static AnimatorControllerLayer DesktopLayer(AnimatorController c)
        {
            var layer = NewLayer(c, "Pen Desktop");
            var sm = layer.stateMachine;
            AnimationClip Clip(bool desktop) => SaveClip($"Pen Desktop_{(desktop ? "On" : "Off")}", 0,
                B(Path_Ink, typeof(VRCParentConstraint), "IsActive", desktop ? 1 : 0),
                B(Path_Ink, typeof(Transform), "m_LocalPosition.x", 0),
                B(Path_Ink, typeof(Transform), "m_LocalPosition.y", 0),
                B(Path_Ink, typeof(Transform), "m_LocalPosition.z", PenLength),
                B(Path_Ink, typeof(Transform), "localEulerAnglesRaw.x", 0),
                B(Path_Ink, typeof(Transform), "localEulerAnglesRaw.y", 0),
                B(Path_Ink, typeof(Transform), "localEulerAnglesRaw.z", 0));
            var sVR = AddState(sm, "VR", Clip(false), new Vector2(300, 50));
            var sDesk = AddState(sm, "Desktop", Clip(true), new Vector2(300, 150));
            sm.defaultState = sVR;
            Instant(sVR, sDesk).AddCondition(AnimatorConditionMode.Equals, 0, P_VRMode);
            Instant(sDesk, sVR).AddCondition(AnimatorConditionMode.NotEqual, 0, P_VRMode);
            return layer;
        }

        // 取り消し用の値をインクに渡す Direct Blend Tree（MA の共有レイヤーに入れる）
        //  - 線の番号 → 粒の回転（startRotation, ラジアン）
        //  - 隠す範囲の数と各範囲 → インクのマテリアル (_K, _A1.._B8)
        static BlendTree BuildUndoTree()
        {
            var path = $"{TreeDir}/Undo.asset";
            AssetDatabase.DeleteAsset(path);
            var root = new BlendTree { name = "Pen Undo", blendType = BlendTreeType.Direct };
            AssetDatabase.CreateAsset(root, path);

            void Linear(string param, float max, string clipName, Type type, string prop, float valueAtMax)
            {
                var tree = Tree1D(root, clipName, param,
                    (SaveClip(clipName + "_0", 0, B(Path_Ink, type, prop, 0)), 0f),
                    (SaveClip(clipName + "_Max", 0, B(Path_Ink, type, prop, valueAtMax)), max));
                root.AddChild(tree);
            }

            Linear(P_Tag, TagMax, "Undo Tag", typeof(ParticleSystem), "InitialModule.startRotation.scalar", TagMax / TagPerRadian);
            Linear(P_Count, UndoSlots, "Undo Count", typeof(ParticleSystemRenderer), "material._K", UndoSlots);
            for (int i = 1; i <= UndoSlots; i++)
            {
                Linear(P_From(i), TagMax, $"Undo From{i}", typeof(ParticleSystemRenderer), $"material._A{i}", TagMax);
                Linear(P_To(i), TagMax, $"Undo To{i}", typeof(ParticleSystemRenderer), $"material._B{i}", TagMax);
            }

            // Direct Blend Tree の重みは常に 1
            var children = root.children;
            for (int i = 0; i < children.Length; i++) children[i].directBlendParameter = P_One;
            root.children = children;
            EditorUtility.SetDirty(root);
            return root;
        }

        // Count（float）が k と等しい
        static void CountIs(AnimatorStateTransition t, int k)
        {
            t.AddCondition(AnimatorConditionMode.Greater, k - 0.5f, P_Count);
            t.AddCondition(AnimatorConditionMode.Less, k + 0.5f, P_Count);
        }

        // 条件なしですぐ移る（Pen/One は常に 1）
        static void Always(AnimatorState from, AnimatorState to) =>
            Instant(from, to).AddCondition(AnimatorConditionMode.Greater, 0.5f, P_One);

        static AnimatorState FindState(AnimatorControllerLayer layer, string name)
        {
            foreach (var s in layer.stateMachine.states) if (s.state.name == name) return s.state;
            throw new Exception($"{layer.name} に {name} がありません");
        }

        // ---- Parameter Driver ----
        // Local Only を切る: 取り消し用の値は同期しないので、見ている全員がそれぞれ同じ計算をする
        static void Driver(AnimatorState s, params VRC_AvatarParameterDriver.Parameter[] ops)
        {
            var d = s.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
            d.localOnly = false;
            d.parameters = new List<VRC_AvatarParameterDriver.Parameter>(ops);
        }

        static VRC_AvatarParameterDriver.Parameter SetP(string name, float v) => new VRC_AvatarParameterDriver.Parameter
        { type = VRC_AvatarParameterDriver.ChangeType.Set, name = name, value = v };

        static VRC_AvatarParameterDriver.Parameter AddP(string name, float v) => new VRC_AvatarParameterDriver.Parameter
        { type = VRC_AvatarParameterDriver.ChangeType.Add, name = name, value = v };

        static VRC_AvatarParameterDriver.Parameter CopyP(string dest, string source) => new VRC_AvatarParameterDriver.Parameter
        { type = VRC_AvatarParameterDriver.ChangeType.Copy, name = dest, source = source };

        static AnimatorControllerLayer ToggleLayer(AnimatorController c, string name, string param, string[] paths, bool activeWhenTrue)
        {
            var layer = NewLayer(c, name);
            var sm = layer.stateMachine;
            AnimationClip Clip(bool active)
            {
                var bs = new List<Bind>();
                foreach (var p in paths) bs.Add(B(p, typeof(GameObject), "m_IsActive", active ? 1 : 0));
                return SaveClip($"{name}_{(active ? "On" : "Off")}", 0, bs.ToArray());
            }
            var sFalse = AddState(sm, "False", Clip(!activeWhenTrue), new Vector2(300, 50));
            var sTrue = AddState(sm, "True", Clip(activeWhenTrue), new Vector2(300, 150));
            sm.defaultState = sFalse;
            Instant(sFalse, sTrue).AddCondition(AnimatorConditionMode.If, 0, param);
            Instant(sTrue, sFalse).AddCondition(AnimatorConditionMode.IfNot, 0, param);
            return layer;
        }

        static AnimatorStateTransition Instant(AnimatorState from, AnimatorState to)
        {
            var t = from.AddTransition(to);
            t.hasExitTime = false;
            t.hasFixedDuration = true;
            t.duration = 0;
            t.canTransitionToSelf = false;
            return t;
        }

        static void Exit(AnimatorState from, AnimatorState to)
        {
            var t = from.AddTransition(to);
            t.hasExitTime = true;
            t.exitTime = 1f;
            t.hasFixedDuration = true;
            t.duration = 0;
        }

        // ---- クリップ ----
        struct Bind { public string path; public Type type; public string prop; public float value; }
        static Bind B(string path, Type type, string prop, float value) => new Bind { path = path, type = type, prop = prop, value = value };

        // 既にあるクリップは消さずに中身だけ書き換える。消して作り直すと、
        //  - 左右のアニメーターで共有しているクリップを 2 つ目が作り直したとき、1 つ目の参照が切れる
        //  - ファイルの GUID が変わり、パッケージを入れ直した先で参照が切れる
        static AnimationClip SaveClip(string name, float length, params Bind[] binds)
        {
            var path = $"{ClipDir}/{name}.anim";
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            bool isNew = clip == null;
            if (isNew) clip = new AnimationClip { name = name };
            else clip.ClearCurves();
            var end = length > 0 ? length : 1f / 60f;
            foreach (var b in binds)
            {
                var curve = new AnimationCurve(new Keyframe(0, b.value), new Keyframe(end, b.value));
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(b.path, b.type, b.prop), curve);
            }
            if (isNew) AssetDatabase.CreateAsset(clip, path);
            else EditorUtility.SetDirty(clip);
            return clip;
        }

        // =====================================================================
        // メニュー
        // =====================================================================
        static VRCExpressionsMenu BuildMenu()
        {
            // 環状のアイコン: 真上が 0、時計回りに 1（ラジアルを回す向きと同じ）。彩度・明度・透明度は赤のときの変化
            var hueIcon = RingIcon("Icon_Hue", t => Color.HSVToRGB(t, 1, 1));
            var satIcon = RingIcon("Icon_Saturation", t => Color.HSVToRGB(0, t, 1));
            var valIcon = RingIcon("Icon_Value", t => Color.HSVToRGB(0, 1, t));
            var alphaIcon = RingIcon("Icon_Alpha", t => new Color(1, 0, 0, t), checker: true);
            var color = SaveMenu("Menu_Color",
                WithIcon(Radial("色相", P_Hue), hueIcon), WithIcon(Radial("彩度", P_Sat), satIcon),
                WithIcon(Radial("明度", P_Val), valIcon), WithIcon(Radial("透明度", P_Alpha), alphaIcon));
            var width = SaveMenu("Menu_Width",
                Radial("太さ", P_Width), Toggle("押し込みで太さを変える", P_PressureWidth), Radial("強弱の幅", P_PressureRange),
                Radial("強弱のなめらかさ", P_PressureSmooth), Toggle("速さで太さを変える", P_SpeedWidth));
            var main = SaveMenu("Menu_Pen",
                Toggle("ペンを出す", P_Enable),
                Button("全部消す", P_Clear),
                WithIcon(SubMenu("色", color), hueIcon),
                SubMenu("太さ", width));
            return SaveMenu("Menu_Root", SubMenu("ペン", main));
        }

        static VRCExpressionsMenu.Control WithIcon(VRCExpressionsMenu.Control c, Texture2D icon) { c.icon = icon; return c; }

        const int IconSize = 256;

        // 環状のアイコンを PNG で作る。color(t) は環の位置 t (0..1) の色。checker なら透けて見えるよう市松模様の上に重ねる
        static Texture2D RingIcon(string name, Func<float, Color> color, bool checker = false)
        {
            var path = $"{IconDir}/{name}.png";
            var tex = new Texture2D(IconSize, IconSize, TextureFormat.RGBA32, false);
            var px = new Color[IconSize * IconSize];
            float c = (IconSize - 1) * 0.5f, outer = IconSize * 0.47f, inner = IconSize * 0.27f, cell = IconSize / 16f;
            for (int y = 0; y < IconSize; y++)
                for (int x = 0; x < IconSize; x++)
                {
                    float dx = x - c, dy = y - c, r = Mathf.Sqrt(dx * dx + dy * dy);
                    // 縁は 1 ピクセルでなめらかに
                    float cover = Mathf.Clamp01(outer - r + 0.5f) * Mathf.Clamp01(r - inner + 0.5f);
                    if (cover <= 0) { px[y * IconSize + x] = Color.clear; continue; }
                    // 真上から時計回り（テクスチャは y が上向き）
                    float t = Mathf.Repeat(Mathf.Atan2(dx, dy) / (2 * Mathf.PI), 1f);
                    var col = color(t);
                    if (checker)
                    {
                        bool odd = ((int)Mathf.Floor(x / cell) + (int)Mathf.Floor(y / cell)) % 2 == 1;
                        var bg = odd ? new Color(0.45f, 0.45f, 0.45f) : new Color(0.9f, 0.9f, 0.9f);
                        col = Color.Lerp(bg, new Color(col.r, col.g, col.b), col.a);
                    }
                    col.a = cover;
                    px[y * IconSize + x] = col;
                }
            tex.SetPixels(px);
            tex.Apply();
            File.WriteAllBytes(path, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Default;
            importer.alphaIsTransparency = true;
            importer.mipmapEnabled = false;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.maxTextureSize = IconSize;
            importer.textureCompression = TextureImporterCompression.CompressedHQ;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        static VRCExpressionsMenu.Control Toggle(string label, string p) => new VRCExpressionsMenu.Control
        { name = label, type = VRCExpressionsMenu.Control.ControlType.Toggle, parameter = new VRCExpressionsMenu.Control.Parameter { name = p }, value = 1 };

        static VRCExpressionsMenu.Control Button(string label, string p) => new VRCExpressionsMenu.Control
        { name = label, type = VRCExpressionsMenu.Control.ControlType.Button, parameter = new VRCExpressionsMenu.Control.Parameter { name = p }, value = 1 };

        static VRCExpressionsMenu.Control Radial(string label, string p) => new VRCExpressionsMenu.Control
        {
            name = label,
            type = VRCExpressionsMenu.Control.ControlType.RadialPuppet,
            parameter = new VRCExpressionsMenu.Control.Parameter { name = "" },
            subParameters = new[] { new VRCExpressionsMenu.Control.Parameter { name = p } },
        };

        static VRCExpressionsMenu.Control SubMenu(string label, VRCExpressionsMenu sub) => new VRCExpressionsMenu.Control
        {
            name = label,
            type = VRCExpressionsMenu.Control.ControlType.SubMenu,
            parameter = new VRCExpressionsMenu.Control.Parameter { name = "" },
            subMenu = sub,
        };

        static VRCExpressionsMenu SaveMenu(string name, params VRCExpressionsMenu.Control[] controls)
        {
            // クリップと同じく、消さずに中身だけ書き換える（消して作り直すとプレハブからの参照が切れることがある）
            var path = $"{MenuDir}/{name}.asset";
            var m = AssetDatabase.LoadAssetAtPath<VRCExpressionsMenu>(path);
            if (m == null)
            {
                m = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
                m.controls = new List<VRCExpressionsMenu.Control>(controls);
                AssetDatabase.CreateAsset(m, path);
            }
            else
            {
                m.controls = new List<VRCExpressionsMenu.Control>(controls);
                EditorUtility.SetDirty(m);
            }
            return m;
        }

        // =====================================================================
        // ペンのメッシュ（回転体）
        // =====================================================================
        // 部位番号（UV2.x）: シェーダーで描き分ける
        const float PartBody = 0, PartRing = 1, PartWindow = 2, PartTip = 3;

        static Mesh BuildPenMesh()
        {
            const float ring = 0.002f; // 輪の幅
            // 断面 (z, 半径) を後ろから先へ。半径 0 の点で端を閉じる
            var rear = new[]
            {
                new Vector2(0f, 0f), new Vector2(0f, PenRadius * 0.8f), new Vector2(0.0015f, PenRadius),
                new Vector2(WindowStart - ring, PenRadius), new Vector2(WindowStart - ring, 0f),
            };
            var ringA = new[]
            {
                new Vector2(WindowStart - ring, 0f), new Vector2(WindowStart - ring, RingRadius),
                new Vector2(WindowStart, RingRadius), new Vector2(WindowStart, 0f),
            };
            var window = new[]
            {
                new Vector2(WindowStart, 0f), new Vector2(WindowStart, PenRadius * 0.95f),
                new Vector2(WindowEnd, PenRadius * 0.95f), new Vector2(WindowEnd, 0f),
            };
            var ringB = new[]
            {
                new Vector2(WindowEnd, 0f), new Vector2(WindowEnd, RingRadius),
                new Vector2(WindowEnd + ring, RingRadius), new Vector2(WindowEnd + ring, 0f),
            };
            var front = new[]
            {
                new Vector2(WindowEnd + ring, 0f), new Vector2(WindowEnd + ring, PenRadius),
                new Vector2(PenLength - 0.022f, PenRadius), new Vector2(PenLength - 0.008f, PenRadius * 0.35f),
                new Vector2(PenLength - 0.002f, PenRadius * 0.15f), new Vector2(PenLength, 0f),
            };
            // ペン先の球: 半径 1 の球を作ってから、頂点を中心に集めて法線だけ残す（大きさはシェーダーで決める）
            var sphere = new Vector2[11];
            for (int i = 0; i <= 10; i++)
            {
                float t = Mathf.PI * i / 10f;
                sphere[i] = new Vector2(-Mathf.Cos(t), Mathf.Sin(t));
            }
            var tip = Lathe("Tip", sphere);
            var tipVerts = tip.vertices;
            var tipNormals = new Vector3[tipVerts.Length];
            var tipCenter = new Vector3(0, 0, PenLength);
            for (int i = 0; i < tipVerts.Length; i++)
            {
                tipNormals[i] = tipVerts[i].normalized;
                tipVerts[i] = tipCenter;
            }
            tip.vertices = tipVerts;
            tip.normals = tipNormals;

            var parts = new (Mesh mesh, float id)[]
            {
                (Lathe("Rear", rear), PartBody), (Lathe("RingA", ringA), PartRing),
                (Lathe("Window", window), PartWindow), (Lathe("RingB", ringB), PartRing),
                (Lathe("Front", front), PartBody), (tip, PartTip),
            };
            var combine = new CombineInstance[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var m = parts[i].mesh;
                var ids = new List<Vector2>();
                for (int v = 0; v < m.vertexCount; v++) ids.Add(new Vector2(parts[i].id, 0));
                m.SetUVs(1, ids);
                combine[i] = new CombineInstance { mesh = m, transform = Matrix4x4.identity };
            }
            var pen = new Mesh { name = "PenBody" };
            pen.CombineMeshes(combine, true, false);
            // ペン先の球はシェーダーで最大 WidthMax まで広がるので、その分バウンズを広げる
            var b = pen.bounds;
            b.Encapsulate(new Bounds(tipCenter, Vector3.one * WidthMax));
            pen.bounds = b;
            foreach (var p in parts) Object.DestroyImmediate(p.mesh);

            var path = MeshDir + "/PenMesh.asset";
            AssetDatabase.DeleteAsset(path);
            AssetDatabase.CreateAsset(pen, path);
            return pen;
        }

        // 断面の線分ごとに頂点を分けるので、角はくっきり・円周方向はなめらかになる
        static Mesh Lathe(string name, params Vector2[][] profiles)
        {
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();
            foreach (var prof in profiles)
            {
                float zMin = prof[0].x, zMax = prof[prof.Length - 1].x;
                for (int s = 0; s < prof.Length - 1; s++)
                {
                    var a = prof[s];
                    var b = prof[s + 1];
                    if (a == b) continue;
                    int start = verts.Count;
                    for (int i = 0; i <= PenSides; i++)
                    {
                        float u = (float)i / PenSides;
                        float ang = u * Mathf.PI * 2f;
                        float cos = Mathf.Cos(ang), sin = Mathf.Sin(ang);
                        verts.Add(new Vector3(cos * a.y, sin * a.y, a.x));
                        verts.Add(new Vector3(cos * b.y, sin * b.y, b.x));
                        uvs.Add(new Vector2(u, Mathf.InverseLerp(zMin, zMax, a.x)));
                        uvs.Add(new Vector2(u, Mathf.InverseLerp(zMin, zMax, b.x)));
                    }
                    for (int i = 0; i < PenSides; i++)
                    {
                        int i0 = start + i * 2, i1 = i0 + 1, i2 = i0 + 2, i3 = i0 + 3;
                        // 外向きの面になる順番
                        tris.Add(i0); tris.Add(i2); tris.Add(i1);
                        tris.Add(i1); tris.Add(i2); tris.Add(i3);
                    }
                }
            }
            var mesh = new Mesh { name = name };
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        // ---- 共通 ----
        static Material SaveMaterial(Material m, string path)
        {
            var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (existing != null) { existing.shader = m.shader; existing.CopyPropertiesFromMaterial(m); EditorUtility.SetDirty(existing); return existing; }
            AssetDatabase.CreateAsset(m, path);
            return m;
        }

        static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            var parent = Path.GetDirectoryName(path).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
        }
    }
}
