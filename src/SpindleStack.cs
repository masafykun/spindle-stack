using System.Collections.Generic;
using UnityEngine;

// SPINDLE — a 3D physics stack tower (timing one-tap), built to be DISTINCT from the studio's two
// existing stackers:
//   * SKY STACK (Ketchapp "Stack"): a sliding slab, tap to drop, LATERAL overhang is SLICED off, the
//     footprint narrows. Skill = read lateral timing. No toppling.
//   * TIPPING POINT: CENTER-OF-MASS balance. A pendulum drops a block; off-centre drops shift the mass
//     and add a directional LEAN; push past the tipping point and the tower falls one way.
//
//   SPINDLE's core is ROTATIONAL ALIGNMENT. Each plank hovers above the tower SPINNING about the
//   vertical axis. One tap LOCKS its yaw. You must lock it TRUE to the plank below (a glowing ghost
//   frame shows the target orientation). Because the planks are long rectangles, a 90°-off lock lands
//   as an ugly CROSS. Every sloppy lock adds WOBBLE — the whole tower trembles harder and faster the
//   shakier it gets; hit the wobble limit and it topples. PERFECT locks SNAP dead-true, calm the tower
//   (recover wobble) and chain a pentatonic TRUE-LOCK fever (x2). So: SKY STACK is "don't shrink",
//   TIPPING POINT is "don't tip", SPINDLE is "lock it straight — don't shake apart". The skill is
//   reading a spin and timing an angular snap, not a lateral slide.
//
// 100% code-generated for reliable WebGL (engine stripping disabled): NO Rigidbody / NO colliders —
// everything is pure Transform + arithmetic (coin-cruiser lesson). Falling / topple hand-integrated.
// Glowing things use unlit Sprites/Default (URP/Unlit gets stripped -> null -> black screen). Default
// scene camera/light are stripped and rebuilt so AutoShot reads Camera.main.
public class SpindleStack : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__Spindle");
        go.AddComponent<SpindleStack>();
        DontDestroyOnLoad(go);
    }

    // ---- plank geometry (long rectangle so rotation reads strongly) ----
    const float PLK_L = 3.05f;   // length (local X before yaw)
    const float PLK_H = 0.56f;   // thickness (Y)
    const float PLK_D = 1.18f;   // depth (local Z)

    // ---- alignment / wobble tuning ----
    const float PERFECT_DEG = 7f;    // |angle err| <= this -> PERFECT (snaps true, calms tower)
    const float GOOD_DEG    = 21f;   // <= this -> GOOD (safe, small wobble)
    const float WOBBLE_LIMIT = 1.0f; // wobble >= this -> topple
    const float WOBBLE_RECOVER = 0.34f; // perfect lock calms the tower
    const float MAX_SWAY = 5.2f;     // degrees of tremble at max wobble (while still standing)
    const int   FEVER_NEED = 4;      // consecutive PERFECTs to light TRUE-LOCK fever

    enum State { Playing, Dropping, Toppling, Over }
    State state = State.Playing;

    class Plank
    {
        public Transform tr;      // parented under towerRoot
        public float yaw;         // local yaw (deg) of this plank
        public int layer;         // 0 = base
        public Material mat; public Color col;
        public float pop;         // landing squash timer
    }

    readonly List<Plank> planks = new List<Plank>();

    // the spinning plank waiting to be locked (child of towerRoot, hovers above top)
    Transform spinPlank; Material spinMat;
    float spinYaw, spinSpeed = 90f, spinDir = 1f;
    float dropLocalY, dropVY, lockedYaw;

    // scene refs
    Transform towerRoot;          // pivots at base; trembles/topples via rotation
    Transform cam; Camera camComp;
    Transform sky;
    Transform ghostRoot;          // target-yaw outline frame at the top surface
    readonly List<Transform> ghostBars = new List<Transform>();
    TextMesh hudScore, hudBest, comboText, banner, dbg, hint, feverText;
    Transform wobBack, wobFill, wobTick;
    Transform flashQuad;

    // run state
    int score, best, height, perfectChain, bestChain, perfects, sloppies;
    float wobble;                 // instability accumulator [0..WOBBLE_LIMIT]
    float toppleAng, toppleVel; float toppleAxisZ = 1f, toppleAxisX = 0f;
    bool fever; int feverCount; float scoreMult = 1f;
    float baseTopY;               // local Y of top surface of highest plank
    float camY, camYVel;
    float bannerTimer, calmGlow;
    float swayPhase;

    // input
    bool wantDrop; bool ptrDownNow, ptrWasDown;
    bool attract = true; float attractTimer, attractTargetHeight = 40f, attractDesiredErr;

    // layout
    float halfH = 6f, halfW = 9f, hudScale = 1f;
    const float HUD_Z = 7f, FOV = 42f;
    bool showDbg; float fps;
    float overDelay;

    // ============================================================ boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("spindle_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildSpinPlank();
        BuildGhost();
        BuildHud();
        ResetRun();
    }

    // ============================================================ materials
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.4f, bool emissive = false, float emi = 0.7f)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emissive && m.HasProperty("_EmissionColor")) { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", c * emi); }
        return m;
    }

    // Unlit full-bright — renders its colour regardless of lighting. Sprites/Default is guaranteed in
    // the WebGL build (URP/Unlit gets stripped). Cull Off so quads show both faces.
    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    static void SetBase(Material m, Color c)
    {
        if (m == null) return;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
    }

    // vivid cool->warm HSV cycle per layer so the spire reads as a rainbow of locked planks
    static Color LayerColor(int layer)
    {
        float h = (0.55f + layer * 0.043f) % 1f;   // start cyan, cycle
        return Color.HSVToRGB(h, 0.66f, 1f);
    }

    // ============================================================ environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.94f, 0.85f);
        sun.intensity = 1.08f;
        sun.transform.rotation = Quaternion.Euler(40f, 30f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.40f, 0.46f, 0.64f);
        RenderSettings.ambientEquatorColor = new Color(0.24f, 0.24f, 0.38f);
        RenderSettings.ambientGroundColor  = new Color(0.07f, 0.07f, 0.13f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.16f, 0.16f, 0.30f);
        RenderSettings.fogStartDistance = 30f;
        RenderSettings.fogEndDistance = 115f;

        sky = GameObject.CreatePrimitive(PrimitiveType.Quad).transform;
        NoCollide(sky.gameObject); sky.name = "Sky";
        sky.localScale = new Vector3(320f, 200f, 1f);
        var sm = MatUnlit(Color.white);
        sm.mainTexture = MakeSkyTex();
        sky.GetComponent<Renderer>().sharedMaterial = sm;

        // distant city silhouette for depth
        var silMat = Mat(new Color(0.12f, 0.12f, 0.22f), 0f, 0.1f);
        var rng = new System.Random(11);
        for (int i = 0; i < 28; i++)
        {
            var b = GameObject.CreatePrimitive(PrimitiveType.Cube);
            NoCollide(b); b.name = "Sil";
            float bx = -74f + i * 5.4f + (float)rng.NextDouble() * 2f;
            float bw = 3f + (float)rng.NextDouble() * 2.6f;
            float bh = 8f + (float)rng.NextDouble() * 28f;
            b.transform.localScale = new Vector3(bw, bh, bw);
            b.transform.position = new Vector3(bx, bh * 0.5f - 6f, 64f);
            b.GetComponent<Renderer>().sharedMaterial = silMat;
        }

        // base pedestal (does NOT tremble — the fulcrum sits on it)
        var ped = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        NoCollide(ped); ped.name = "Pedestal";
        ped.transform.localScale = new Vector3(2.7f, 0.5f, 2.7f);
        ped.transform.position = new Vector3(0f, -1.0f, 0f);
        ped.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.15f, 0.17f, 0.28f), 0.3f, 0.5f, true, 0.22f);

        var glowRing = new GameObject("BaseGlow");
        glowRing.AddComponent<MeshFilter>().sharedMesh = DiscMesh(1.5f, 44);
        glowRing.AddComponent<MeshRenderer>().sharedMaterial = MatUnlit(new Color(0.5f, 0.9f, 1f, 0.9f));
        glowRing.transform.position = new Vector3(0f, -0.72f, 0f);
        glowRing.transform.rotation = Quaternion.Euler(90f, 0f, 0f);

        towerRoot = new GameObject("TowerRoot").transform;
        towerRoot.position = new Vector3(0f, -0.75f, 0f);   // pivot at pedestal top
    }

    static Texture2D MakeSkyTex()
    {
        int H = 128, W = 4; var t = new Texture2D(W, H);
        Color top = new Color(0.07f, 0.07f, 0.18f);
        Color mid = new Color(0.30f, 0.20f, 0.44f);
        Color bot = new Color(0.85f, 0.42f, 0.46f);
        for (int y = 0; y < H; y++)
        {
            float f = y / (float)(H - 1);
            Color c = f > 0.5f ? Color.Lerp(mid, top, (f - 0.5f) * 2f)
                               : Color.Lerp(bot, mid, f * 2f);
            for (int x = 0; x < W; x++) t.SetPixel(x, y, c);
        }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; return t;
    }

    static Mesh DiscMesh(float r, int seg)
    {
        var v = new Vector3[seg + 1]; var tri = new int[seg * 3];
        v[0] = Vector3.zero;
        for (int i = 0; i < seg; i++)
        {
            float a = i * Mathf.PI * 2f / seg;
            v[i + 1] = new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
        }
        for (int i = 0; i < seg; i++)
        {
            tri[i * 3] = 0; tri[i * 3 + 1] = 1 + i; tri[i * 3 + 2] = 1 + (i + 1) % seg;
        }
        var m = new Mesh(); m.vertices = v; m.triangles = tri; m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }

    // ============================================================ camera
    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.10f, 0.09f, 0.20f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 260f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 4f, -15f);
        cam.rotation = Quaternion.Euler(8f, 0f, 0f);
    }

    // ============================================================ planks
    Plank AddPlank(float yaw, int layer, bool isBase)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        NoCollide(go); go.name = "Plk" + layer;
        go.transform.SetParent(towerRoot, false);
        go.transform.localScale = new Vector3(PLK_L, PLK_H, PLK_D);
        go.transform.localPosition = new Vector3(0f, layer * PLK_H + PLK_H * 0.5f, 0f);
        go.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
        var col = isBase ? new Color(0.30f, 0.34f, 0.48f) : LayerColor(layer);
        var m = Mat(col, 0.15f, 0.6f, true, isBase ? 0.2f : 0.5f);
        go.GetComponent<Renderer>().sharedMaterial = m;
        var p = new Plank { tr = go.transform, yaw = yaw, layer = layer, mat = m, col = col, pop = 0f };
        planks.Add(p);
        return p;
    }

    void BuildSpinPlank()
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        NoCollide(go); go.name = "SpinPlank";
        go.transform.SetParent(towerRoot, false);
        go.transform.localScale = new Vector3(PLK_L, PLK_H, PLK_D);
        spinMat = Mat(LayerColor(1), 0.15f, 0.6f, true, 0.75f);
        go.GetComponent<Renderer>().sharedMaterial = spinMat;
        spinPlank = go.transform;
    }

    void ArmSpinPlank()
    {
        Color c = LayerColor(height + 1);
        SetBase(spinMat, c);
        if (spinMat.HasProperty("_EmissionColor")) spinMat.SetColor("_EmissionColor", c * 0.8f);
        spinPlank.gameObject.SetActive(true);
        // start offset from perfect so a full readable spin precedes the sweet spot
        spinYaw = SupportYaw() + 55f;
        spinDir = (height % 2 == 0) ? 1f : -1f;
        // difficulty ramp: spin faster as tower climbs (time-window to nail the lock shrinks)
        spinSpeed = Mathf.Min(78f + height * 4.2f, 250f);
    }

    void BuildGhost()
    {
        ghostRoot = new GameObject("GhostFrame").transform;
        ghostRoot.SetParent(towerRoot, false);
        var gm = MatUnlit(new Color(0.55f, 1f, 0.95f, 0.7f));
        float t = 0.07f, hl = PLK_L * 0.5f, hd = PLK_D * 0.5f;
        // 4 thin edge bars forming the target footprint outline
        for (int i = 0; i < 4; i++)
        {
            var bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            NoCollide(bar); bar.name = "GBar" + i;
            bar.transform.SetParent(ghostRoot, false);
            bar.GetComponent<Renderer>().sharedMaterial = gm;
            if (i < 2) { bar.transform.localScale = new Vector3(PLK_L, t, t); bar.transform.localPosition = new Vector3(0f, 0f, (i == 0 ? 1 : -1) * hd); }
            else       { bar.transform.localScale = new Vector3(t, t, PLK_D); bar.transform.localPosition = new Vector3((i == 2 ? 1 : -1) * hl, 0f, 0f); }
            ghostBars.Add(bar.transform);
        }
    }

    // ============================================================ HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align = TextAlignment.Center)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor; t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, float emi, bool unlit = false)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = unlit ? MatUnlit(c) : Mat(c, 0f, 0.5f, true, emi);
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.085f, Color.white, TextAnchor.UpperLeft, TextAlignment.Left);
        hudBest  = MakeText(0.060f, new Color(0.8f, 0.9f, 1f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText = MakeText(0.11f, new Color(0.7f, 1f, 0.9f), TextAnchor.UpperLeft, TextAlignment.Left);
        feverText = MakeText(0.10f, new Color(1f, 0.85f, 0.3f), TextAnchor.UpperLeft, TextAlignment.Left);
        banner   = MakeText(0.12f, Color.white, TextAnchor.MiddleCenter);
        hint     = MakeText(0.05f, new Color(0.9f, 0.95f, 1f), TextAnchor.MiddleCenter);
        dbg      = MakeText(0.04f, new Color(0.7f, 1f, 0.8f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        // WOBBLE meter (horizontal, top edge): fill grows with instability, green->red
        wobBack = MakeBar(new Color(0.10f, 0.12f, 0.2f), 0.1f);
        wobFill = MakeBar(new Color(0.3f, 0.95f, 0.6f), 0.6f, true);
        wobTick = MakeBar(new Color(1f, 0.4f, 0.35f), 0.9f, true); // danger threshold marker

        flashQuad = MakeBar(new Color(1f, 1f, 1f, 0f), 0f, true);
        flashQuad.localPosition = new Vector3(0f, 0f, HUD_Z + 0.5f);
        flashQuad.localScale = new Vector3(halfW * 4f, halfH * 4f, 1f);
    }

    float wobMeterW = 6f, wobMeterY = 4f, wobMeterH = 0.3f, wobMeterX0 = 0f;

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        hudScale = Mathf.Clamp(halfW / 7.0f, 0.34f, 1.25f);
        float ix = halfW * 0.94f;
        bool portrait = aspect < 0.95f;

        // wobble meter = full-width strip along the very top edge
        float mW = halfW * 1.9f, mH = halfH * 0.030f, mY = halfH * 0.955f;
        PlaceBar(wobBack, 0f, mY, mW, mH);
        wobMeterW = mW; wobMeterY = mY; wobMeterH = mH; wobMeterX0 = -mW * 0.5f;
        PlaceBar(wobTick, mW * 0.5f, mY, mW * 0.012f, mH * 2.0f); // limit at far right

        float topY2 = halfH * 0.86f;
        hudScore.transform.localPosition = new Vector3(-ix, topY2, HUD_Z);
        if (portrait)
        {
            hudScore.characterSize = 0.052f * hudScale;
            hudBest.anchor = TextAnchor.UpperLeft; hudBest.alignment = TextAlignment.Left;
            hudBest.transform.localPosition = new Vector3(-ix, halfH * 0.58f, HUD_Z); hudBest.characterSize = 0.046f * hudScale;
            comboText.transform.localPosition = new Vector3(-ix, halfH * 0.44f, HUD_Z); comboText.characterSize = 0.050f * hudScale;
            feverText.transform.localPosition = new Vector3(-ix, halfH * 0.34f, HUD_Z); feverText.characterSize = 0.056f * hudScale;
        }
        else
        {
            hudScore.characterSize = 0.082f * hudScale;
            hudBest.anchor = TextAnchor.UpperRight; hudBest.alignment = TextAlignment.Right;
            hudBest.transform.localPosition = new Vector3(ix, topY2, HUD_Z); hudBest.characterSize = 0.055f * hudScale;
            comboText.transform.localPosition = new Vector3(-ix, halfH * 0.42f, HUD_Z); comboText.characterSize = 0.062f * hudScale;
            feverText.transform.localPosition = new Vector3(-ix, halfH * 0.30f, HUD_Z); feverText.characterSize = 0.070f * hudScale;
        }
        dbg.transform.localPosition = new Vector3(-ix, -halfH * 0.24f, HUD_Z); dbg.characterSize = 0.04f * hudScale;

        bool over = state == State.Over;
        float bannerY = over ? -halfH * 0.05f : halfH * 0.32f;
        float bannerSize = over ? (portrait ? 0.072f : 0.094f) : (portrait ? 0.088f : 0.11f);
        banner.transform.localPosition = new Vector3(0f, bannerY, HUD_Z); banner.characterSize = bannerSize * hudScale;
        hint.transform.localPosition = new Vector3(0f, -halfH * 0.82f, HUD_Z); hint.characterSize = 0.05f * hudScale;
    }

    void PlaceBar(Transform b, float cx, float cy, float w, float h)
    {
        b.localPosition = new Vector3(cx, cy, HUD_Z);
        b.localScale = new Vector3(w, h, 1f);
    }

    void ShowCornerHud(bool on)
    {
        hudScore.gameObject.SetActive(on); hudBest.gameObject.SetActive(on);
        comboText.gameObject.SetActive(on); feverText.gameObject.SetActive(on);
        wobBack.gameObject.SetActive(on); wobFill.gameObject.SetActive(on); wobTick.gameObject.SetActive(on);
    }

    void SetAlpha(Transform t, float a)
    {
        var r = t.GetComponent<Renderer>();
        if (r == null) return;
        var c = r.sharedMaterial.color; c.a = a; r.sharedMaterial.color = c;
    }

    void Flash(Color c) { flashQuad.GetComponent<Renderer>().sharedMaterial.color = c; }

    // ============================================================ run reset
    void ResetRun()
    {
        foreach (var p in planks) if (p.tr) Destroy(p.tr.gameObject);
        planks.Clear();

        state = State.Playing;
        score = 0; height = 0; perfectChain = 0; bestChain = 0; perfects = 0; sloppies = 0;
        wobble = 0f; toppleAng = 0f; toppleVel = 0f;
        fever = false; feverCount = 0; scoreMult = 1f;
        towerRoot.localRotation = Quaternion.identity;
        camY = 0f; camYVel = 0f;
        overDelay = 0f; bannerTimer = 0f; calmGlow = 0f; swayPhase = 0f;

        AddPlank(0f, 0, true);
        baseTopY = PLK_H;

        attract = true; attractTimer = 0f; attractTargetHeight = Random.Range(26f, 52f); attractDesiredErr = 0f;

        ArmSpinPlank();
        SetAlpha(flashQuad, 0f);
        ShowCornerHud(true);
        comboText.text = ""; feverText.text = ""; banner.text = "";
        hint.text = "TAP / SPACE = LOCK\nstop the spin TRUE to the frame — don't shake apart";
        AdjustHud();
        RefreshHud();
    }

    // ============================================================ update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, 0.05f);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }
        ReadInput();

        switch (state)
        {
            case State.Playing:  UpdatePlaying(dt); break;
            case State.Dropping: UpdateDropping(dt); break;
            case State.Toppling: UpdateToppling(dt); break;
            case State.Over:     UpdateOver(dt); break;
        }

        UpdateSpinVisual(dt);
        UpdateTremble(dt);
        UpdateCamera(dt);
        UpdatePlanksFx(dt);
        UpdateVisualFx(dt);
        AdjustHud();          // every frame: keeps HUD responsive to resize + repositions the over-card
        RefreshHud();
        ptrWasDown = ptrDownNow;
        wantDrop = false;
    }

    void ReadInput()
    {
        ptrDownNow = false;
        bool tap = false;
        if (Input.touchCount > 0)
        {
            var t = Input.GetTouch(0);
            ptrDownNow = t.phase != TouchPhase.Ended && t.phase != TouchPhase.Canceled;
            if (t.phase == TouchPhase.Began) tap = true;
        }
        else
        {
            ptrDownNow = Input.GetMouseButton(0);
            if (Input.GetMouseButtonDown(0)) tap = true;
        }
        bool key = Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.UpArrow)
                || Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.Return);
        if (tap || key) { wantDrop = true; attract = false; attractTimer = 6f; }
    }

    // -------------------------------------------------- support yaw / alignment error
    float SupportYaw() { return planks.Count == 0 ? 0f : planks[planks.Count - 1].yaw; }

    // folded angular error to support, in [0,90] (planks have 180° footprint symmetry)
    float AlignErr(float yaw)
    {
        float d = Mathf.Abs(Mathf.DeltaAngle(SupportYaw(), yaw)) % 180f;
        if (d > 90f) d = 180f - d;
        return d;
    }

    // -------------------------------------------------- playing (plank spins, waiting for lock)
    void UpdatePlaying(float dt)
    {
        spinYaw += spinSpeed * spinDir * dt;
        if (spinYaw > 720f) spinYaw -= 720f; if (spinYaw < -720f) spinYaw += 720f;
        if (attract) AttractLogic(dt);
        if (wantDrop) BeginDrop();
    }

    void BeginDrop()
    {
        lockedYaw = spinYaw;
        dropLocalY = (height + 3.2f) * PLK_H;   // start high (hover height)
        dropVY = 0f;
        state = State.Dropping;
    }

    // -------------------------------------------------- dropping (plank falls to the stack)
    void UpdateDropping(float dt)
    {
        dropVY -= 46f * dt;
        dropLocalY += dropVY * dt;
        float targetY = height * PLK_H + PLK_H + PLK_H * 0.5f;   // sit atop current top plank
        if (dropLocalY <= targetY)
        {
            dropLocalY = targetY;
            LockPlank();
        }
    }

    void LockPlank()
    {
        float e = AlignErr(lockedYaw);
        bool perfect = e <= PERFECT_DEG;
        bool good = e <= GOOD_DEG;
        int newLayer = height + 1;

        // perfects snap dead-true so a clean chain stays a perfect column
        float placeYaw = perfect ? SupportYaw() : lockedYaw;
        var p = AddPlank(placeYaw, newLayer, false);
        p.pop = 1f;
        height = newLayer;
        baseTopY = (height + 1) * PLK_H;

        // ---- wobble bookkeeping: sloppier locks shake the tower more ----
        int gain;
        if (perfect)
        {
            perfectChain++; perfects++;
            bestChain = Mathf.Max(bestChain, perfectChain);
            wobble = Mathf.Max(0f, wobble - WOBBLE_RECOVER); // a true lock CALMS the tower
            gain = Mathf.RoundToInt((15 + newLayer) * scoreMult);
            int[] penta = { 0, 2, 4, 7, 9 };
            float f = 523.25f * Mathf.Pow(2f, penta[Mathf.Min(perfectChain - 1, 4)] / 12f) * (1f + (perfectChain / 5) * 0.5f);
            Juice.Blip(f, 0.09f, 0.5f); Juice.Blip(f * 1.5f, 0.07f, 0.28f);
            comboText.text = "TRUE x" + perfectChain;
            bannerTimer = 0.6f; calmGlow = 1f;
            Juice.Pop(WorldTop(), new Color(0.6f, 1f, 0.9f), 12);
            feverCount++;
            if (!fever && feverCount >= FEVER_NEED) { fever = true; scoreMult = 2f; Flash(new Color(0.4f, 1f, 0.85f, 0.4f)); Juice.Score(); Juice.Shake(0.3f); }
        }
        else
        {
            perfectChain = 0;
            if (fever) { fever = false; scoreMult = 1f; }
            feverCount = 0;
            // wobble added scales with how crooked the lock is
            float add = 0.05f + (e / 90f) * 0.62f;
            wobble += add;
            if (!good) { sloppies++; comboText.text = ""; Juice.Shake(0.1f + e / 90f * 0.2f); }
            else comboText.text = "";
            gain = Mathf.RoundToInt(6 + newLayer * 0.5f);
            Juice.Blip(320f - e * 2.2f, 0.08f, 0.35f);
        }
        score += gain;
        Juice.Score(WorldTop());

        // milestone fanfare
        if (height % 10 == 0)
        {
            score += 100; bannerTimer = 0.8f; comboText.text = "HEIGHT " + height + "!  +100";
            Juice.Blip(784f, 0.12f, 0.4f); Juice.Blip(1046f, 0.1f, 0.3f);
        }

        // ---- topple check ----
        if (wobble >= WOBBLE_LIMIT) { BeginTopple(); return; }

        ArmSpinPlank();
        state = State.Playing;
    }

    Vector3 WorldTop()
    {
        if (planks.Count == 0) return towerRoot.position;
        return planks[planks.Count - 1].tr.position + Vector3.up * PLK_H * 0.5f;
    }

    // -------------------------------------------------- toppling (game over animation)
    void BeginTopple()
    {
        state = State.Toppling;
        // fall in the direction the tower is currently swaying
        float sx = Mathf.Sin(swayPhase);
        float sz = Mathf.Cos(swayPhase * 0.83f);
        toppleAxisZ = (sx >= 0f ? 1f : -1f);
        toppleAxisX = Mathf.Clamp(sz * 0.5f, -0.5f, 0.5f);
        toppleVel = 34f;
        spinPlank.gameObject.SetActive(false);
        ghostRoot.gameObject.SetActive(false);
        Juice.Lose(); Juice.Shake(0.6f);
        Flash(new Color(1f, 0.3f, 0.22f, 0.55f));
        overDelay = 1.4f;
        best = Mathf.Max(best, score);
        PlayerPrefs.SetInt("spindle_best", best); PlayerPrefs.Save();
        banner.text = ""; hint.text = "";
        ShowCornerHud(false);
    }

    void UpdateToppling(float dt)
    {
        toppleVel += 130f * dt;
        toppleAng += toppleVel * dt;
        float a = Mathf.Min(toppleAng, 96f);
        towerRoot.localRotation = Quaternion.Euler(toppleAxisX * a, 0f, -toppleAxisZ * a);
        overDelay -= dt;
        if (overDelay <= 0f)
        {
            state = State.Over;
            comboText.text = ""; feverText.text = "";
            banner.text = "TOPPLED!\nHEIGHT " + height + "\nSCORE " + score
                        + "\nBEST  " + best + "\n\nTAP / R  to rebuild";
            overDelay = 1.2f;
        }
    }

    void UpdateOver(float dt)
    {
        if (wantDrop || Input.GetKeyDown(KeyCode.R)) { ResetRun(); return; }
        if (!attract) { attractTimer -= dt; if (attractTimer <= 0f) attract = true; }
        if (attract) { overDelay -= dt; if (overDelay <= 0f) ResetRun(); }
    }

    // -------------------------------------------------- spinning plank + ghost frame visuals
    void UpdateSpinVisual(float dt)
    {
        float topSurfaceLocalY = height * PLK_H + PLK_H;   // local Y of top plank's upper face

        // ghost frame sits on the top surface, oriented to the SUPPORT yaw (the target)
        bool showAim = state == State.Playing || state == State.Dropping;
        ghostRoot.gameObject.SetActive(showAim);
        if (showAim)
        {
            ghostRoot.localPosition = new Vector3(0f, topSurfaceLocalY + 0.02f, 0f);
            ghostRoot.localRotation = Quaternion.Euler(0f, SupportYaw(), 0f);
            // pulse the frame brighter as the spinning plank nears alignment (reads the sweet spot)
            float near = 1f - Mathf.Clamp01(AlignErr(spinYaw) / 45f);
            Color gc = Color.Lerp(new Color(0.4f, 0.8f, 0.95f, 0.5f), new Color(0.7f, 1f, 0.7f, 0.95f), near);
            foreach (var b in ghostBars) SetBase(b.GetComponent<Renderer>().sharedMaterial, gc);
        }

        if (state == State.Playing)
        {
            spinPlank.gameObject.SetActive(true);
            spinPlank.localPosition = new Vector3(0f, (height + 3.2f) * PLK_H, 0f);
            spinPlank.localRotation = Quaternion.Euler(0f, spinYaw, 0f);
        }
        else if (state == State.Dropping)
        {
            spinPlank.gameObject.SetActive(true);
            spinPlank.localPosition = new Vector3(0f, dropLocalY, 0f);
            spinPlank.localRotation = Quaternion.Euler(0f, lockedYaw, 0f);
        }
        else spinPlank.gameObject.SetActive(false);
    }

    // -------------------------------------------------- wobble -> tower tremble
    void UpdateTremble(float dt)
    {
        if (state == State.Playing || state == State.Dropping)
        {
            float w = Mathf.Clamp01(wobble / WOBBLE_LIMIT);
            float freq = 1.8f + w * 5.0f;                 // shakier towers tremble faster
            swayPhase += freq * dt;
            float amp = w * MAX_SWAY;
            float sx = Mathf.Sin(swayPhase) * amp;
            float sz = Mathf.Cos(swayPhase * 0.83f) * amp * 0.6f;
            towerRoot.localRotation = Quaternion.Euler(sz, 0f, -sx);
        }
    }

    // -------------------------------------------------- camera follows the growing top
    void UpdateCamera(float dt)
    {
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        float topWorldY = towerRoot.position.y + baseTopY;
        float targetFocusY = Mathf.Max(0.6f, topWorldY - 1.1f);
        camY = Mathf.SmoothDamp(camY, targetFocusY, ref camYVel, 0.30f);

        float zoom = Mathf.Clamp(1.55f / aspect, 1f, 2.2f);
        float dist = (14.5f + Mathf.Min(height, 8) * 0.35f) * zoom;
        Vector3 focus = new Vector3(0f, camY, 0f);
        Vector3 camPos = new Vector3(0f, camY + 3.2f, -dist);
        cam.position = camPos;
        cam.rotation = Quaternion.LookRotation(focus - camPos, Vector3.up);
        if (sky) sky.position = new Vector3(0f, camY + 3.2f, 130f);
    }

    // -------------------------------------------------- plank landing squash + calm glow
    void UpdatePlanksFx(float dt)
    {
        for (int i = 0; i < planks.Count; i++)
        {
            var p = planks[i];
            if (p.pop > 0f)
            {
                p.pop = Mathf.Max(0f, p.pop - dt * 4f);
                float sq = 1f + Mathf.Sin(p.pop * Mathf.PI) * 0.16f;
                p.tr.localScale = new Vector3(PLK_L * sq, PLK_H * (2f - sq), PLK_D * sq);
                if (p.pop <= 0f) p.tr.localScale = new Vector3(PLK_L, PLK_H, PLK_D);
            }
        }
    }

    // -------------------------------------------------- HUD refresh
    void RefreshHud()
    {
        hudScore.text = "SCORE  " + score + "\nHEIGHT  " + height;
        hudBest.text  = "BEST  " + best;

        // wobble fill grows left->right, green -> amber -> red near the limit
        float w = Mathf.Clamp01(wobble / WOBBLE_LIMIT);
        float fw = wobMeterW * w;
        wobFill.localPosition = new Vector3(wobMeterX0 + fw * 0.5f, wobMeterY, HUD_Z - 0.01f);
        wobFill.localScale = new Vector3(Mathf.Max(0.001f, fw), wobMeterH * 0.72f, 1f);
        Color wc = w < 0.55f ? Color.Lerp(new Color(0.3f, 0.95f, 0.6f), new Color(1f, 0.85f, 0.3f), w / 0.55f)
                             : Color.Lerp(new Color(1f, 0.85f, 0.3f), new Color(1f, 0.25f, 0.2f), (w - 0.55f) / 0.45f);
        SetBase(wobFill.GetComponent<Renderer>().sharedMaterial, wc);

        feverText.text = fever ? "TRUE-LOCK  x2" : "";
    }

    // -------------------------------------------------- misc fx
    void UpdateVisualFx(float dt)
    {
        var fr = flashQuad.GetComponent<Renderer>();
        var fc = fr.sharedMaterial.color;
        if (fc.a > 0.001f) { fc.a = Mathf.Lerp(fc.a, 0f, dt * 4f); fr.sharedMaterial.color = fc; }

        if (bannerTimer > 0f) { bannerTimer -= dt; if (bannerTimer <= 0f && state != State.Over) comboText.text = ""; }
        if (calmGlow > 0f) calmGlow = Mathf.Max(0f, calmGlow - dt * 1.5f);

        if (Time.time > 7f && state == State.Playing && height > 2) hint.text = "";

        if (showDbg)
            dbg.text = string.Format(
                "fps {0:00}  state {1}  height {2}\nwobble {3:0.00}/{4:0.0}  err {5:0.0}deg\nspinYaw {6:0.0} spd {7:0.0} dir {8:+0;-0}\nperfChain {9} best {10}  fever {11} mult x{12:0}\nattract {13} planks {14}",
                fps, state, height, wobble, WOBBLE_LIMIT, AlignErr(state == State.Playing ? spinYaw : lockedYaw),
                spinYaw, spinSpeed, spinDir, perfectChain, bestChain, fever, scoreMult, attract, planks.Count);
    }

    // -------------------------------------------------- attract autopilot (idle demo)
    void AttractLogic(float dt)
    {
        attractTimer -= dt;
        float e = AlignErr(spinYaw);
        if (Mathf.Abs(e - attractDesiredErr) < 4f && attractTimer < 0f)
        {
            wantDrop = true;
            attractTimer = 0.14f;
            // mostly true locks (calm), occasional deliberate sloppy one to show wobble build
            attractDesiredErr = (Random.value < 0.72f) ? 0f : Random.Range(14f, 30f);
        }
        // once tall enough for a demo, deliberately shake it apart so it topples and resets
        if (height > attractTargetHeight) attractDesiredErr = Random.Range(40f, 60f);
    }
}
