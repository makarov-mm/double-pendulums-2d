// DoublePendulum — chaos visualization on raw Win32 + WGL + OpenGL 3.3 core.
// Zero external dependencies.
//
//   N double pendulums, initial theta1 separated by 0.01 degrees, integrated
//   with RK4 on the exact equations of motion. Three layers are drawn:
//     * a fading trail of the tips (feedback buffer), kept short so it never
//       turns to mush,
//     * the live pendulum arms (pivot -> bob1 -> bob2) as a translucent fan,
//     * bright dots at every bob so the pendulums themselves are visible.
//
//   dotnet run -c Release
//
// Author: portfolio piece, no-library style (P/Invoke only).

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class Program
{
    // ---- simulation parameters ------------------------------------------
    const int N = 512;
    const double G = 9.81;
    const double L1 = 1.0, L2 = 1.0;
    const double M1 = 1.0, M2 = 1.0;
    const double Theta0_1 = 2.40;
    const double Theta0_2 = 2.40;
    const double SepDeg = 0.0001;
    const double Dt = 0.0010;   // physics timestep (s) — lower = slower
    const int SubSteps = 4;        // substeps per displayed frame

    const int SIM = 1400;     // square feedback buffer resolution
    const float Fade = 0.10f;    // trail decay per frame (higher = shorter trail)
    const float TipAlpha = 0.40f;    // tip-trail line opacity
    const float ArmAlpha = 0.22f;    // live arm opacity
    const float BobSize = 4.0f;     // bob dot size (px)

    static readonly double[] T1 = new double[N];
    static readonly double[] T2 = new double[N];
    static readonly double[] W1 = new double[N];
    static readonly double[] W2 = new double[N];

    static readonly float[] Tips = new float[N * 3];          // tip strip: x,y,hue
    static readonly float[] Arms = new float[N * 4 * 3];       // 2 segments * 2 verts * 3
    static readonly float[] Bobs = new float[N * 2 * 3];       // bob1 + bob2 points

    static int _w = 1080, _h = 1080;
    static bool _running = true;
    static Win.WndProc _wndProcRef;

    [STAThread]
    static void Main()
    {
        InitPendulums();

        IntPtr hInstance = Win.GetModuleHandleW(IntPtr.Zero);
        const string cls = "DoublePendulumGLWindow";

        _wndProcRef = WindowProc;
        var wc = new Win.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win.WNDCLASSEX>(),
            style = Win.CS_OWNDC | Win.CS_HREDRAW | Win.CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcRef),
            hInstance = hInstance,
            hCursor = Win.LoadCursorW(IntPtr.Zero, (IntPtr)Win.IDC_ARROW),
            lpszClassName = cls,
        };
        if (Win.RegisterClassExW(ref wc) == 0)
            throw new Exception("RegisterClassEx failed: " + Marshal.GetLastWin32Error());

        IntPtr hwnd = Win.CreateWindowExW(
            0, cls, "Chaos Theory — 512 double pendulums — C#/OpenGL",
            Win.WS_OVERLAPPEDWINDOW | Win.WS_VISIBLE,
            Win.CW_USEDEFAULT, Win.CW_USEDEFAULT, _w, _h,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
            throw new Exception("CreateWindowEx failed: " + Marshal.GetLastWin32Error());

        IntPtr hdc = Win.GetDC(hwnd);
        IntPtr ctx = CreateGLContext(hdc);
        GL.Load();
        if (GL.wglSwapIntervalEXT != null) GL.wglSwapIntervalEXT(1);

        if (Win.GetClientRect(hwnd, out var rc)) { _w = rc.right - rc.left; _h = rc.bottom - rc.top; }

        uint lineProg = BuildProgram(LineVS, LineFS);
        uint fadeProg = BuildProgram(QuadVS, FadeFS);
        uint presentProg = BuildProgram(QuadVS, PresentFS);
        uint bobProg = BuildProgram(BobVS, BobFS);

        int uAspect = GL.glGetUniformLocation(lineProg, Ascii("uAspect"));
        int uScaleL = GL.glGetUniformLocation(lineProg, Ascii("uScale"));
        int uAlpha = GL.glGetUniformLocation(lineProg, Ascii("uAlpha"));

        int uScaleFade = GL.glGetUniformLocation(fadeProg, Ascii("uScale"));
        int uFade = GL.glGetUniformLocation(fadeProg, Ascii("uFade"));

        int uScaleP = GL.glGetUniformLocation(presentProg, Ascii("uScale"));
        int uTex = GL.glGetUniformLocation(presentProg, Ascii("uTex"));

        int uScaleB = GL.glGetUniformLocation(bobProg, Ascii("uScale"));
        int uSizeB = GL.glGetUniformLocation(bobProg, Ascii("uSize"));

        uint tipVao = MakeDynVao(Tips.Length, out uint tipVbo);
        uint armVao = MakeDynVao(Arms.Length, out uint armVbo);
        uint bobVao = MakeDynVao(Bobs.Length, out uint bobVbo);
        uint quadVao = MakeQuadVao();
        MakeFbo(SIM, SIM, out uint fbo, out uint fboTex);

        GL.glEnable(GL.GL_VERTEX_PROGRAM_POINT_SIZE);
        GL.glLineWidth(1.3f);

        var clock = Stopwatch.StartNew();

        while (_running)
        {
            while (Win.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, Win.PM_REMOVE))
            {
                if (msg.message == Win.WM_QUIT) { _running = false; break; }
                Win.TranslateMessage(ref msg);
                Win.DispatchMessageW(ref msg);
            }
            if (!_running) break;

            for (int s = 0; s < SubSteps; s++) StepAll(Dt);
            BuildGeometry();
            Upload(tipVbo, Tips);
            Upload(armVbo, Arms);
            Upload(bobVbo, Bobs);

            // letterbox scale (square sim -> window)
            float a = (float)_w / _h;
            float sx = a >= 1f ? 1f / a : 1f;
            float sy = a >= 1f ? 1f : a;

            // --- pass 1: tip trail into feedback buffer ---
            GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, fbo);
            GL.glViewport(0, 0, SIM, SIM);
            GL.glEnable(GL.GL_BLEND);

            GL.glBlendFunc(GL.GL_SRC_ALPHA, GL.GL_ONE_MINUS_SRC_ALPHA);
            GL.glUseProgram(fadeProg);
            GL.glUniform2f(uScaleFade, 1f, 1f);
            GL.glUniform1f(uFade, Fade);
            GL.glBindVertexArray(quadVao);
            GL.glDrawArrays(GL.GL_TRIANGLE_STRIP, 0, 4);

            GL.glBlendFunc(GL.GL_SRC_ALPHA, GL.GL_ONE);
            GL.glUseProgram(lineProg);
            GL.glUniform1f(uAspect, 1f);
            GL.glUniform2f(uScaleL, 1f, 1f);
            GL.glUniform1f(uAlpha, TipAlpha);
            GL.glBindVertexArray(tipVao);
            GL.glDrawArrays(GL.GL_LINE_STRIP, 0, N);

            // --- pass 2: present trail to window ---
            GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, 0);
            GL.glViewport(0, 0, _w, _h);
            GL.glDisable(GL.GL_BLEND);
            GL.glClearColor(0f, 0f, 0f, 1f);
            GL.glClear(GL.GL_COLOR_BUFFER_BIT);

            GL.glUseProgram(presentProg);
            GL.glUniform2f(uScaleP, sx, sy);
            GL.glUniform1i(uTex, 0);
            GL.glBindTexture(GL.GL_TEXTURE_2D, fboTex);
            GL.glBindVertexArray(quadVao);
            GL.glDrawArrays(GL.GL_TRIANGLE_STRIP, 0, 4);

            // --- pass 3: live arms + bobs on top ---
            GL.glEnable(GL.GL_BLEND);
            GL.glBlendFunc(GL.GL_SRC_ALPHA, GL.GL_ONE);

            GL.glUseProgram(lineProg);
            GL.glUniform1f(uAspect, 1f);
            GL.glUniform2f(uScaleL, sx, sy);
            GL.glUniform1f(uAlpha, ArmAlpha);
            GL.glBindVertexArray(armVao);
            GL.glDrawArrays(GL.GL_LINES, 0, N * 4);

            GL.glUseProgram(bobProg);
            GL.glUniform2f(uScaleB, sx, sy);
            GL.glUniform1f(uSizeB, BobSize);
            GL.glBindVertexArray(bobVao);
            GL.glDrawArrays(GL.GL_POINTS, 0, N * 2);

            Win.SwapBuffers(hdc);
        }

        Win.wglMakeCurrent(IntPtr.Zero, IntPtr.Zero);
        Win.wglDeleteContext(ctx);
        Win.ReleaseDC(hwnd, hdc);
    }

    static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win.WM_SIZE:
                int lp = (int)(long)lParam;
                _w = Math.Max(1, lp & 0xFFFF);
                _h = Math.Max(1, (lp >> 16) & 0xFFFF);
                return IntPtr.Zero;
            case Win.WM_DESTROY:
                Win.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Win.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    // ---- physics ---------------------------------------------------------
    static void InitPendulums()
    {
        double sep = SepDeg * Math.PI / 180.0;
        for (int i = 0; i < N; i++)
        {
            T1[i] = Theta0_1 + i * sep;
            T2[i] = Theta0_2;
            W1[i] = 0.0;
            W2[i] = 0.0;
        }
    }

    static void Deriv(double t1, double t2, double w1, double w2,
                      out double dt1, out double dt2, out double dw1, out double dw2)
    {
        double d = t1 - t2;
        double den = 2 * M1 + M2 - M2 * Math.Cos(2 * t1 - 2 * t2);
        dt1 = w1;
        dt2 = w2;
        dw1 = (-G * (2 * M1 + M2) * Math.Sin(t1)
               - M2 * G * Math.Sin(t1 - 2 * t2)
               - 2 * Math.Sin(d) * M2 * (w2 * w2 * L2 + w1 * w1 * L1 * Math.Cos(d)))
              / (L1 * den);
        dw2 = (2 * Math.Sin(d) * (w1 * w1 * L1 * (M1 + M2)
               + G * (M1 + M2) * Math.Cos(t1)
               + w2 * w2 * L2 * M2 * Math.Cos(d)))
              / (L2 * den);
    }

    static void StepAll(double h)
    {
        for (int i = 0; i < N; i++)
        {
            double t1 = T1[i], t2 = T2[i], w1 = W1[i], w2 = W2[i];
            Deriv(t1, t2, w1, w2, out double k1a, out double k1b, out double k1c, out double k1d);
            Deriv(t1 + 0.5 * h * k1a, t2 + 0.5 * h * k1b, w1 + 0.5 * h * k1c, w2 + 0.5 * h * k1d,
                  out double k2a, out double k2b, out double k2c, out double k2d);
            Deriv(t1 + 0.5 * h * k2a, t2 + 0.5 * h * k2b, w1 + 0.5 * h * k2c, w2 + 0.5 * h * k2d,
                  out double k3a, out double k3b, out double k3c, out double k3d);
            Deriv(t1 + h * k3a, t2 + h * k3b, w1 + h * k3c, w2 + h * k3d,
                  out double k4a, out double k4b, out double k4c, out double k4d);
            T1[i] = t1 + h / 6.0 * (k1a + 2 * k2a + 2 * k3a + k4a);
            T2[i] = t2 + h / 6.0 * (k1b + 2 * k2b + 2 * k3b + k4b);
            W1[i] = w1 + h / 6.0 * (k1c + 2 * k2c + 2 * k3c + k4c);
            W2[i] = w2 + h / 6.0 * (k1d + 2 * k2d + 2 * k3d + k4d);
        }
    }

    // tips strip + arms (pivot->bob1->bob2) + bob points, all in sim-NDC
    static void BuildGeometry()
    {
        float scale = 0.9f / (float)(L1 + L2);
        for (int i = 0; i < N; i++)
        {
            double x1 = L1 * Math.Sin(T1[i]);
            double y1 = -L1 * Math.Cos(T1[i]);
            double x2 = x1 + L2 * Math.Sin(T2[i]);
            double y2 = y1 - L2 * Math.Cos(T2[i]);

            float b1x = (float)x1 * scale, b1y = (float)y1 * scale;
            float b2x = (float)x2 * scale, b2y = (float)y2 * scale;
            float hue = (float)i / (N - 1);

            int t = i * 3;
            Tips[t] = b2x; Tips[t + 1] = b2y; Tips[t + 2] = hue;

            int a = i * 12;                 // pivot -> bob1
            Arms[a] = 0f; Arms[a + 1] = 0f; Arms[a + 2] = hue;
            Arms[a + 3] = b1x; Arms[a + 4] = b1y; Arms[a + 5] = hue;
            Arms[a + 6] = b1x; Arms[a + 7] = b1y; Arms[a + 8] = hue;   // bob1 -> bob2
            Arms[a + 9] = b2x; Arms[a + 10] = b2y; Arms[a + 11] = hue;

            int b = i * 6;
            Bobs[b] = b1x; Bobs[b + 1] = b1y; Bobs[b + 2] = hue;
            Bobs[b + 3] = b2x; Bobs[b + 4] = b2y; Bobs[b + 5] = hue;
        }
    }

    // ---- GPU helpers -----------------------------------------------------
    static uint MakeDynVao(int floats, out uint vbo)
    {
        uint vao = 0; vbo = 0;
        GL.glGenVertexArrays(1, ref vao);
        GL.glBindVertexArray(vao);
        GL.glGenBuffers(1, ref vbo);
        GL.glBindBuffer(GL.GL_ARRAY_BUFFER, vbo);
        GL.glBufferData(GL.GL_ARRAY_BUFFER, (IntPtr)(floats * sizeof(float)), IntPtr.Zero, GL.GL_DYNAMIC_DRAW);
        int stride = 3 * sizeof(float);
        GL.glVertexAttribPointer(0, 2, GL.GL_FLOAT, 0, stride, (IntPtr)0);
        GL.glEnableVertexAttribArray(0);
        GL.glVertexAttribPointer(1, 1, GL.GL_FLOAT, 0, stride, (IntPtr)(2 * sizeof(float)));
        GL.glEnableVertexAttribArray(1);
        return vao;
    }

    static void Upload(uint vbo, float[] data)
    {
        GL.glBindBuffer(GL.GL_ARRAY_BUFFER, vbo);
        GCHandle h = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            GL.glBufferData(GL.GL_ARRAY_BUFFER, (IntPtr)(data.Length * sizeof(float)),
                            h.AddrOfPinnedObject(), GL.GL_DYNAMIC_DRAW);
        }
        finally { h.Free(); }
    }

    static uint MakeQuadVao()
    {
        float[] q =
        {
            -1f, -1f, 0f, 0f,
             1f, -1f, 1f, 0f,
            -1f,  1f, 0f, 1f,
             1f,  1f, 1f, 1f,
        };
        uint vao = 0, vbo = 0;
        GL.glGenVertexArrays(1, ref vao);
        GL.glBindVertexArray(vao);
        GL.glGenBuffers(1, ref vbo);
        GL.glBindBuffer(GL.GL_ARRAY_BUFFER, vbo);
        GCHandle h = GCHandle.Alloc(q, GCHandleType.Pinned);
        try
        {
            GL.glBufferData(GL.GL_ARRAY_BUFFER, (IntPtr)(q.Length * sizeof(float)),
                            h.AddrOfPinnedObject(), GL.GL_STATIC_DRAW);
        }
        finally { h.Free(); }
        int stride = 4 * sizeof(float);
        GL.glVertexAttribPointer(0, 2, GL.GL_FLOAT, 0, stride, (IntPtr)0);
        GL.glEnableVertexAttribArray(0);
        GL.glVertexAttribPointer(1, 2, GL.GL_FLOAT, 0, stride, (IntPtr)(2 * sizeof(float)));
        GL.glEnableVertexAttribArray(1);
        return vao;
    }

    static void MakeFbo(int w, int h, out uint fbo, out uint tex)
    {
        tex = 0;
        GL.glGenTextures(1, ref tex);
        GL.glBindTexture(GL.GL_TEXTURE_2D, tex);
        GL.glTexImage2D(GL.GL_TEXTURE_2D, 0, (int)GL.GL_RGBA16F, w, h, 0,
                        GL.GL_RGBA, GL.GL_FLOAT, IntPtr.Zero);
        GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_MIN_FILTER, (int)GL.GL_LINEAR);
        GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_MAG_FILTER, (int)GL.GL_LINEAR);
        GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_WRAP_S, (int)GL.GL_CLAMP_TO_EDGE);
        GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_WRAP_T, (int)GL.GL_CLAMP_TO_EDGE);

        fbo = 0;
        GL.glGenFramebuffers(1, ref fbo);
        GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, fbo);
        GL.glFramebufferTexture2D(GL.GL_FRAMEBUFFER, GL.GL_COLOR_ATTACHMENT0, GL.GL_TEXTURE_2D, tex, 0);
        if (GL.glCheckFramebufferStatus(GL.GL_FRAMEBUFFER) != GL.GL_FRAMEBUFFER_COMPLETE)
            throw new Exception("Framebuffer incomplete");
        GL.glViewport(0, 0, w, h);
        GL.glClearColor(0f, 0f, 0f, 1f);
        GL.glClear(GL.GL_COLOR_BUFFER_BIT);
        GL.glBindFramebuffer(GL.GL_FRAMEBUFFER, 0);
    }

    // ---- shaders ---------------------------------------------------------
    const string LineVS = @"#version 330 core
layout(location=0) in vec2  aPos;
layout(location=1) in float aHue;
uniform float uAspect;
uniform vec2  uScale;
out float vHue;
void main(){
    vec2 p = aPos;
    if (uAspect >= 1.0) p.x /= uAspect; else p.y *= uAspect;
    gl_Position = vec4(p * uScale, 0.0, 1.0);
    vHue = aHue;
}";

    const string LineFS = @"#version 330 core
in float vHue;
uniform float uAlpha;
out vec4 FragColor;
vec3 hsv2rgb(vec3 c){
    vec4 K = vec4(1.0, 2.0/3.0, 1.0/3.0, 3.0);
    vec3 p = abs(fract(c.xxx + K.xyz) * 6.0 - K.www);
    return c.z * mix(K.xxx, clamp(p - K.xxx, 0.0, 1.0), c.y);
}
void main(){
    vec3 col = hsv2rgb(vec3(vHue, 0.85, 1.0));
    FragColor = vec4(col, uAlpha);
}";

    const string BobVS = @"#version 330 core
layout(location=0) in vec2  aPos;
layout(location=1) in float aHue;
uniform vec2  uScale;
uniform float uSize;
out float vHue;
void main(){
    gl_Position = vec4(aPos * uScale, 0.0, 1.0);
    gl_PointSize = uSize;
    vHue = aHue;
}";

    const string BobFS = @"#version 330 core
in float vHue;
out vec4 FragColor;
vec3 hsv2rgb(vec3 c){
    vec4 K = vec4(1.0, 2.0/3.0, 1.0/3.0, 3.0);
    vec3 p = abs(fract(c.xxx + K.xyz) * 6.0 - K.www);
    return c.z * mix(K.xxx, clamp(p - K.xxx, 0.0, 1.0), c.y);
}
void main(){
    vec2 d = gl_PointCoord - 0.5;
    float r = length(d) * 2.0;
    float a = smoothstep(1.0, 0.0, r);
    vec3 col = mix(hsv2rgb(vec3(vHue, 0.7, 1.0)), vec3(1.0), 0.4);
    FragColor = vec4(col, a);
}";

    const string QuadVS = @"#version 330 core
layout(location=0) in vec2 aPos;
layout(location=1) in vec2 aUV;
uniform vec2 uScale;
out vec2 vUV;
void main(){
    vUV = aUV;
    gl_Position = vec4(aPos * uScale, 0.0, 1.0);
}";

    const string FadeFS = @"#version 330 core
uniform float uFade;
out vec4 FragColor;
void main(){ FragColor = vec4(0.0, 0.0, 0.0, uFade); }";

    const string PresentFS = @"#version 330 core
in vec2 vUV;
uniform sampler2D uTex;
out vec4 FragColor;
void main(){
    vec3 c = texture(uTex, vUV).rgb;
    c = c / (c + vec3(0.7));
    FragColor = vec4(pow(c, vec3(0.85)), 1.0);
}";

    static uint BuildProgram(string vsSrc, string fsSrc)
    {
        uint vs = Compile(GL.GL_VERTEX_SHADER, vsSrc);
        uint fs = Compile(GL.GL_FRAGMENT_SHADER, fsSrc);
        uint p = GL.glCreateProgram();
        GL.glAttachShader(p, vs);
        GL.glAttachShader(p, fs);
        GL.glLinkProgram(p);
        int ok = 0; GL.glGetProgramiv(p, GL.GL_LINK_STATUS, ref ok);
        if (ok == 0)
        {
            var log = new byte[2048]; int len = 0;
            GL.glGetProgramInfoLog(p, log.Length, ref len, log);
            throw new Exception("Link error: " + System.Text.Encoding.ASCII.GetString(log, 0, len));
        }
        GL.glDeleteShader(vs); GL.glDeleteShader(fs);
        return p;
    }

    static uint Compile(uint type, string src)
    {
        uint sh = GL.glCreateShader(type);
        IntPtr str = Marshal.StringToHGlobalAnsi(src);
        try { GL.glShaderSource(sh, 1, new[] { str }, IntPtr.Zero); }
        finally { Marshal.FreeHGlobal(str); }
        GL.glCompileShader(sh);
        int ok = 0; GL.glGetShaderiv(sh, GL.GL_COMPILE_STATUS, ref ok);
        if (ok == 0)
        {
            var log = new byte[2048]; int len = 0;
            GL.glGetShaderInfoLog(sh, log.Length, ref len, log);
            throw new Exception("Compile error: " + System.Text.Encoding.ASCII.GetString(log, 0, len));
        }
        return sh;
    }

    static byte[] Ascii(string s)
    {
        var b = new byte[s.Length + 1];
        System.Text.Encoding.ASCII.GetBytes(s, 0, s.Length, b, 0);
        return b;
    }

    static IntPtr CreateGLContext(IntPtr hdc)
    {
        var pfd = new Win.PIXELFORMATDESCRIPTOR
        {
            nSize = (ushort)Marshal.SizeOf<Win.PIXELFORMATDESCRIPTOR>(),
            nVersion = 1,
            dwFlags = Win.PFD_DRAW_TO_WINDOW | Win.PFD_SUPPORT_OPENGL | Win.PFD_DOUBLEBUFFER,
            iPixelType = Win.PFD_TYPE_RGBA,
            cColorBits = 32,
            cDepthBits = 24,
            cStencilBits = 8,
            iLayerType = Win.PFD_MAIN_PLANE,
        };
        int fmt = Win.ChoosePixelFormat(hdc, ref pfd);
        if (fmt == 0) throw new Exception("ChoosePixelFormat failed");
        if (!Win.SetPixelFormat(hdc, fmt, ref pfd)) throw new Exception("SetPixelFormat failed");

        IntPtr tmp = Win.wglCreateContext(hdc);
        Win.wglMakeCurrent(hdc, tmp);

        IntPtr proc = Win.wglGetProcAddress("wglCreateContextAttribsARB");
        if (GL.IsValidProc(proc))
        {
            var create = Marshal.GetDelegateForFunctionPointer<GL.WglCreateContextAttribsARB>(proc);
            int[] attribs = { 0x2091, 3, 0x2092, 3, 0x9126, 0x0001, 0 };
            IntPtr core = create(hdc, IntPtr.Zero, attribs);
            if (core != IntPtr.Zero)
            {
                Win.wglMakeCurrent(hdc, core);
                Win.wglDeleteContext(tmp);
                return core;
            }
        }
        return tmp;
    }
}

// =========================================================================
//  OpenGL entry points
// =========================================================================
internal static class GL
{
    public const uint GL_COLOR_BUFFER_BIT = 0x4000;
    public const uint GL_FLOAT = 0x1406;
    public const uint GL_ARRAY_BUFFER = 0x8892;
    public const uint GL_STATIC_DRAW = 0x88E4;
    public const uint GL_DYNAMIC_DRAW = 0x88E8;
    public const uint GL_VERTEX_SHADER = 0x8B31;
    public const uint GL_FRAGMENT_SHADER = 0x8B30;
    public const uint GL_COMPILE_STATUS = 0x8B81;
    public const uint GL_LINK_STATUS = 0x8B82;
    public const uint GL_POINTS = 0x0000;
    public const uint GL_LINES = 0x0001;
    public const uint GL_LINE_STRIP = 0x0003;
    public const uint GL_TRIANGLE_STRIP = 0x0005;
    public const uint GL_BLEND = 0x0BE2;
    public const uint GL_SRC_ALPHA = 0x0302;
    public const uint GL_ONE = 1;
    public const uint GL_ONE_MINUS_SRC_ALPHA = 0x0303;
    public const uint GL_TEXTURE_2D = 0x0DE1;
    public const uint GL_RGBA = 0x1908;
    public const uint GL_RGBA16F = 0x881A;
    public const uint GL_LINEAR = 0x2601;
    public const uint GL_CLAMP_TO_EDGE = 0x812F;
    public const uint GL_TEXTURE_MIN_FILTER = 0x2801;
    public const uint GL_TEXTURE_MAG_FILTER = 0x2800;
    public const uint GL_TEXTURE_WRAP_S = 0x2802;
    public const uint GL_TEXTURE_WRAP_T = 0x2803;
    public const uint GL_FRAMEBUFFER = 0x8D40;
    public const uint GL_COLOR_ATTACHMENT0 = 0x8CE0;
    public const uint GL_FRAMEBUFFER_COMPLETE = 0x8CD5;
    public const uint GL_VERTEX_PROGRAM_POINT_SIZE = 0x8642;

    [DllImport("opengl32.dll")] public static extern void glClear(uint mask);
    [DllImport("opengl32.dll")] public static extern void glClearColor(float r, float g, float b, float a);
    [DllImport("opengl32.dll")] public static extern void glViewport(int x, int y, int w, int h);
    [DllImport("opengl32.dll")] public static extern void glEnable(uint cap);
    [DllImport("opengl32.dll")] public static extern void glDisable(uint cap);
    [DllImport("opengl32.dll")] public static extern void glBlendFunc(uint s, uint d);
    [DllImport("opengl32.dll")] public static extern void glDrawArrays(uint mode, int first, int count);
    [DllImport("opengl32.dll")] public static extern void glLineWidth(float w);
    [DllImport("opengl32.dll")] public static extern void glGenTextures(int n, ref uint textures);
    [DllImport("opengl32.dll")] public static extern void glBindTexture(uint target, uint tex);
    [DllImport("opengl32.dll")] public static extern void glTexParameteri(uint target, uint pname, int param);
    [DllImport("opengl32.dll")]
    public static extern void glTexImage2D(uint target, int level, int internalFormat,
                                int width, int height, int border, uint format, uint type, IntPtr pixels);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint GlCreateShaderD(uint type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlShaderSourceD(uint s, int c, IntPtr[] str, IntPtr len);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlCompileShaderD(uint s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlGetShaderivD(uint s, uint p, ref int v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlGetShaderInfoLogD(uint s, int max, ref int len, byte[] log);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint GlCreateProgramD();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlAttachShaderD(uint p, uint s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlLinkProgramD(uint p);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlGetProgramivD(uint p, uint pn, ref int v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlGetProgramInfoLogD(uint p, int max, ref int len, byte[] log);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlUseProgramD(uint p);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlDeleteShaderD(uint s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GlGetUniformLocationD(uint p, byte[] name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlUniform1fD(int loc, float v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlUniform2fD(int loc, float a, float b);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlUniform1iD(int loc, int v);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlGenD(int n, ref uint id);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlBindVertexArrayD(uint a);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlBindBufferLikeD(uint t, uint b);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlBufferDataD(uint t, IntPtr size, IntPtr data, uint usage);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlVertexAttribPointerD(uint i, int size, uint type, byte norm, int stride, IntPtr ptr);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlEnableVertexAttribArrayD(uint i);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void GlFramebufferTexture2DD(uint target, uint att, uint textarget, uint tex, int level);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint GlCheckFramebufferStatusD(uint target);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int WglSwapIntervalEXTD(int interval);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate IntPtr WglCreateContextAttribsARB(IntPtr hdc, IntPtr share, int[] attribs);

    public static GlCreateShaderD glCreateShader;
    public static GlShaderSourceD glShaderSource;
    public static GlCompileShaderD glCompileShader;
    public static GlGetShaderivD glGetShaderiv;
    public static GlGetShaderInfoLogD glGetShaderInfoLog;
    public static GlCreateProgramD glCreateProgram;
    public static GlAttachShaderD glAttachShader;
    public static GlLinkProgramD glLinkProgram;
    public static GlGetProgramivD glGetProgramiv;
    public static GlGetProgramInfoLogD glGetProgramInfoLog;
    public static GlUseProgramD glUseProgram;
    public static GlDeleteShaderD glDeleteShader;
    public static GlGetUniformLocationD glGetUniformLocation;
    public static GlUniform1fD glUniform1f;
    public static GlUniform2fD glUniform2f;
    public static GlUniform1iD glUniform1i;
    public static GlGenD glGenVertexArrays;
    public static GlGenD glGenBuffers;
    public static GlGenD glGenFramebuffers;
    public static GlBindVertexArrayD glBindVertexArray;
    public static GlBindBufferLikeD glBindBuffer;
    public static GlBindBufferLikeD glBindFramebuffer;
    public static GlBufferDataD glBufferData;
    public static GlVertexAttribPointerD glVertexAttribPointer;
    public static GlEnableVertexAttribArrayD glEnableVertexAttribArray;
    public static GlFramebufferTexture2DD glFramebufferTexture2D;
    public static GlCheckFramebufferStatusD glCheckFramebufferStatus;
    public static WglSwapIntervalEXTD wglSwapIntervalEXT;

    internal static bool IsValidProc(IntPtr address) => address.ToInt64() is not (-1 or 0 or 1 or 2 or 3);

    static T Get<T>(string name) where T : Delegate
    {
        IntPtr p = Win.wglGetProcAddress(name);
        if (!IsValidProc(p))
            throw new Exception("Failed to load GL function: " + name);
        return Marshal.GetDelegateForFunctionPointer<T>(p);
    }

    public static void Load()
    {
        glCreateShader = Get<GlCreateShaderD>("glCreateShader");
        glShaderSource = Get<GlShaderSourceD>("glShaderSource");
        glCompileShader = Get<GlCompileShaderD>("glCompileShader");
        glGetShaderiv = Get<GlGetShaderivD>("glGetShaderiv");
        glGetShaderInfoLog = Get<GlGetShaderInfoLogD>("glGetShaderInfoLog");
        glCreateProgram = Get<GlCreateProgramD>("glCreateProgram");
        glAttachShader = Get<GlAttachShaderD>("glAttachShader");
        glLinkProgram = Get<GlLinkProgramD>("glLinkProgram");
        glGetProgramiv = Get<GlGetProgramivD>("glGetProgramiv");
        glGetProgramInfoLog = Get<GlGetProgramInfoLogD>("glGetProgramInfoLog");
        glUseProgram = Get<GlUseProgramD>("glUseProgram");
        glDeleteShader = Get<GlDeleteShaderD>("glDeleteShader");
        glGetUniformLocation = Get<GlGetUniformLocationD>("glGetUniformLocation");
        glUniform1f = Get<GlUniform1fD>("glUniform1f");
        glUniform2f = Get<GlUniform2fD>("glUniform2f");
        glUniform1i = Get<GlUniform1iD>("glUniform1i");
        glGenVertexArrays = Get<GlGenD>("glGenVertexArrays");
        glGenBuffers = Get<GlGenD>("glGenBuffers");
        glGenFramebuffers = Get<GlGenD>("glGenFramebuffers");
        glBindVertexArray = Get<GlBindVertexArrayD>("glBindVertexArray");
        glBindBuffer = Get<GlBindBufferLikeD>("glBindBuffer");
        glBindFramebuffer = Get<GlBindBufferLikeD>("glBindFramebuffer");
        glBufferData = Get<GlBufferDataD>("glBufferData");
        glVertexAttribPointer = Get<GlVertexAttribPointerD>("glVertexAttribPointer");
        glEnableVertexAttribArray = Get<GlEnableVertexAttribArrayD>("glEnableVertexAttribArray");
        glFramebufferTexture2D = Get<GlFramebufferTexture2DD>("glFramebufferTexture2D");
        glCheckFramebufferStatus = Get<GlCheckFramebufferStatusD>("glCheckFramebufferStatus");

        IntPtr swap = Win.wglGetProcAddress("wglSwapIntervalEXT");
        if (IsValidProc(swap))
            wglSwapIntervalEXT = Marshal.GetDelegateForFunctionPointer<WglSwapIntervalEXTD>(swap);
    }
}

// =========================================================================
//  Win32 / GDI / WGL P/Invoke
// =========================================================================
internal static class Win
{
    public const uint CS_VREDRAW = 0x0001, CS_HREDRAW = 0x0002, CS_OWNDC = 0x0020;
    public const uint WS_VISIBLE = 0x10000000, WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int CW_USEDEFAULT = unchecked((int)0x80000000);
    public const int IDC_ARROW = 32512;
    public const uint PM_REMOVE = 0x0001;
    public const uint WM_DESTROY = 0x0002, WM_SIZE = 0x0005, WM_QUIT = 0x0012;

    public const uint PFD_DRAW_TO_WINDOW = 0x00000004;
    public const uint PFD_SUPPORT_OPENGL = 0x00000020;
    public const uint PFD_DOUBLEBUFFER = 0x00000001;
    public const byte PFD_TYPE_RGBA = 0;
    public const byte PFD_MAIN_PLANE = 0;

    public delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pt_x;
        public int pt_y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct PIXELFORMATDESCRIPTOR
    {
        public ushort nSize;
        public ushort nVersion;
        public uint dwFlags;
        public byte iPixelType;
        public byte cColorBits;
        public byte cRedBits, cRedShift, cGreenBits, cGreenShift, cBlueBits, cBlueShift;
        public byte cAlphaBits, cAlphaShift;
        public byte cAccumBits, cAccumRedBits, cAccumGreenBits, cAccumBlueBits, cAccumAlphaBits;
        public byte cDepthBits, cStencilBits, cAuxBuffers;
        public byte iLayerType, bReserved;
        public uint dwLayerMask, dwVisibleMask, dwDamageMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetModuleHandleW(IntPtr lpModuleName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr hInstance, IntPtr param);

    [DllImport("user32.dll")] public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] public static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT rc);

    [DllImport("user32.dll")] public static extern bool PeekMessageW(out MSG msg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] public static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("gdi32.dll")] public static extern int ChoosePixelFormat(IntPtr hdc, ref PIXELFORMATDESCRIPTOR pfd);
    [DllImport("gdi32.dll")] public static extern bool SetPixelFormat(IntPtr hdc, int fmt, ref PIXELFORMATDESCRIPTOR pfd);
    [DllImport("gdi32.dll")] public static extern bool SwapBuffers(IntPtr hdc);

    [DllImport("opengl32.dll")] public static extern IntPtr wglCreateContext(IntPtr hdc);
    [DllImport("opengl32.dll")] public static extern bool wglMakeCurrent(IntPtr hdc, IntPtr ctx);
    [DllImport("opengl32.dll")] public static extern bool wglDeleteContext(IntPtr ctx);
    [DllImport("opengl32.dll", CharSet = CharSet.Ansi)]
    public static extern IntPtr wglGetProcAddress(string name);
}
