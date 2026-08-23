// HK dual-screen native GPU blit: a second EGL window surface on the Thor's bottom
// panel, sharing Unity's GLES context. Each frame we composite onto it:
//   1) the dimmed main-screen frame (bgTex, a copy of the main CameraTarget) as a
//      centre-cropped, darkened backdrop  -- option 1: reuse the already-rendered frame
//   2) the HUD RenderTexture (tex, transparent background) alpha-blended on top
// No CPU readback. Driven from Unity's render thread via GL.IssuePluginEvent.
#include <jni.h>
#include <android/native_window.h>
#include <android/native_window_jni.h>
#include <android/log.h>
#include <EGL/egl.h>
#include <GLES3/gl3.h>
#include "IUnityInterface.h"
#include "IUnityGraphics.h"

#define LOG(...) __android_log_print(ANDROID_LOG_INFO, "HKGPU", __VA_ARGS__)

static ANativeWindow* g_window = 0;
static ANativeWindow* g_pending = 0;
static volatile int g_swap = 0;
static volatile GLuint g_texId = 0;
static volatile GLuint g_bgTexId = 0;
static volatile int g_flip = 1;
static volatile int g_bgFlip = 1;
static volatile float g_dim = 0.25f;      // main-frame backdrop brightness (0=black,1=full)
// centre-crop the 16:9 main frame into the 8:7 bottom panel (no distortion, fills height)
static volatile float g_bgUvScaleX = 0.6458f;   // 1240/1920
static volatile float g_bgUvOffX = 0.1771f;     // (1920-1240)/2/1920
static EGLDisplay g_dpy = EGL_NO_DISPLAY;
static EGLSurface g_auxSurf = EGL_NO_SURFACE;
static GLuint g_prog = 0;
static GLint uT=-1, uFlip=-1, uScale=-1, uOff=-1, uTint=-1;

static const char* VS =
 "#version 300 es\n"
 "out vec2 uv;\n"
 "void main(){ vec2 p = vec2(float((gl_VertexID<<1)&2), float(gl_VertexID&2));\n"
 " uv = p; gl_Position = vec4(p*2.0-1.0, 0.0, 1.0); }\n";
static const char* FS =
 "#version 300 es\n"
 "precision mediump float;\n"
 "in vec2 uv; out vec4 o; uniform sampler2D t; uniform int flip;\n"
 "uniform vec2 uvScale; uniform vec2 uvOff; uniform float tint;\n"
 "void main(){ vec2 c = uv;\n"
 " if((flip & 1) != 0) c.y = 1.0 - c.y;\n"
 " if((flip & 2) != 0) c.x = 1.0 - c.x;\n"
 " c = c * uvScale + uvOff;\n"
 " vec4 s = texture(t, c);\n"
 " o = vec4(s.rgb * tint, s.a); }\n";

static GLuint compile(GLenum type, const char* src){
  GLuint s = glCreateShader(type);
  glShaderSource(s,1,&src,0); glCompileShader(s);
  GLint ok=0; glGetShaderiv(s,GL_COMPILE_STATUS,&ok);
  if(!ok){ char log[512]; glGetShaderInfoLog(s,512,0,log); LOG("shader compile err: %s", log); }
  return s;
}
static void ensureGL(){
  if(g_prog) return;
  GLuint vs=compile(GL_VERTEX_SHADER,VS), fs=compile(GL_FRAGMENT_SHADER,FS);
  g_prog=glCreateProgram();
  glAttachShader(g_prog,vs); glAttachShader(g_prog,fs); glLinkProgram(g_prog);
  GLint ok=0; glGetProgramiv(g_prog,GL_LINK_STATUS,&ok);
  if(!ok){ char log[512]; glGetProgramInfoLog(g_prog,512,0,log); LOG("link err: %s", log); }
  glDeleteShader(vs); glDeleteShader(fs);
  uT=glGetUniformLocation(g_prog,"t");
  uFlip=glGetUniformLocation(g_prog,"flip");
  uScale=glGetUniformLocation(g_prog,"uvScale");
  uOff=glGetUniformLocation(g_prog,"uvOff");
  uTint=glGetUniformLocation(g_prog,"tint");
}

static void drawTex(GLuint tex, int flip, float sx, float ox, float tint){
  glActiveTexture(GL_TEXTURE0); glBindTexture(GL_TEXTURE_2D, tex);
  glUniform1i(uT,0); glUniform1i(uFlip, flip);
  glUniform2f(uScale, sx, 1.0f); glUniform2f(uOff, ox, 0.0f);
  glUniform1f(uTint, tint);
  glDrawArrays(GL_TRIANGLES,0,3);
}

static void OnRenderEvent(int eventId){
  EGLDisplay dpy = eglGetCurrentDisplay();
  EGLContext ctx = eglGetCurrentContext();
  if(dpy==EGL_NO_DISPLAY || ctx==EGL_NO_CONTEXT) return;

  if(g_swap){
    if(g_auxSurf!=EGL_NO_SURFACE){ eglDestroySurface(dpy,g_auxSurf); g_auxSurf=EGL_NO_SURFACE; }
    if(g_window){ ANativeWindow_release(g_window); }
    g_window = g_pending; g_pending = 0; g_swap = 0;
  }
  ANativeWindow* w = g_window; GLuint tex = g_texId;
  if(!w || !tex) return;

  EGLSurface mainDraw = eglGetCurrentSurface(EGL_DRAW);
  EGLSurface mainRead = eglGetCurrentSurface(EGL_READ);

  if(g_auxSurf==EGL_NO_SURFACE){
    const EGLint attribs[]={
      EGL_SURFACE_TYPE, EGL_WINDOW_BIT,
      EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
      EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8,
      EGL_NONE };
    EGLConfig cfg; EGLint n=0; eglChooseConfig(dpy,attribs,&cfg,1,&n);
    if(n<1){ LOG("eglChooseConfig found none 0x%x", eglGetError()); return; }
    g_auxSurf=eglCreateWindowSurface(dpy,cfg,w,0);
    if(g_auxSurf==EGL_NO_SURFACE){ LOG("aux surface create failed 0x%x", eglGetError()); return; }
    g_dpy=dpy;
    LOG("aux surface created");
  }

  // save the GL state we touch
  GLint pProg=0,pVBO=0,pTex=0,pActive=0,pVP[4],pFBO=0;
  glGetIntegerv(GL_CURRENT_PROGRAM,&pProg);
  glGetIntegerv(GL_ARRAY_BUFFER_BINDING,&pVBO);
  glGetIntegerv(GL_ACTIVE_TEXTURE,&pActive);
  glActiveTexture(GL_TEXTURE0); glGetIntegerv(GL_TEXTURE_BINDING_2D,&pTex);
  glGetIntegerv(GL_VIEWPORT,pVP);
  glGetIntegerv(GL_FRAMEBUFFER_BINDING,&pFBO);
  GLboolean bBlend=glIsEnabled(GL_BLEND),bDepth=glIsEnabled(GL_DEPTH_TEST),bCull=glIsEnabled(GL_CULL_FACE),bScis=glIsEnabled(GL_SCISSOR_TEST);

  eglMakeCurrent(dpy,g_auxSurf,g_auxSurf,ctx);
  ensureGL();
  int sw=0,sh=0; eglQuerySurface(dpy,g_auxSurf,EGL_WIDTH,&sw); eglQuerySurface(dpy,g_auxSurf,EGL_HEIGHT,&sh);
  glBindFramebuffer(GL_FRAMEBUFFER,0);
  glViewport(0,0,sw,sh);
  glDisable(GL_DEPTH_TEST); glDisable(GL_CULL_FACE); glDisable(GL_SCISSOR_TEST);
  glClearColor(0,0,0,1); glClear(GL_COLOR_BUFFER_BIT);
  glUseProgram(g_prog);
  glBindBuffer(GL_ARRAY_BUFFER,0);

  // 1) dimmed main-screen backdrop (opaque, centre-cropped)
  if(g_bgTexId){
    glDisable(GL_BLEND);
    drawTex(g_bgTexId, g_bgFlip, g_bgUvScaleX, g_bgUvOffX, g_dim);
  }
  // 2) HUD + overlays (transparent bg) alpha-blended on top
  glEnable(GL_BLEND); glBlendFunc(GL_SRC_ALPHA, GL_ONE_MINUS_SRC_ALPHA);
  drawTex(tex, g_flip, 1.0f, 0.0f, 1.0f);
  glDisable(GL_BLEND);

  eglSwapBuffers(dpy,g_auxSurf);

  // restore Unity's surface + the state we changed
  eglMakeCurrent(dpy,mainDraw,mainRead,ctx);
  glBindFramebuffer(GL_FRAMEBUFFER,pFBO);
  glViewport(pVP[0],pVP[1],pVP[2],pVP[3]);
  glUseProgram(pProg);
  glBindBuffer(GL_ARRAY_BUFFER,pVBO);
  glActiveTexture(GL_TEXTURE0); glBindTexture(GL_TEXTURE_2D,pTex);
  glActiveTexture((GLenum)pActive);
  if(bBlend)glEnable(GL_BLEND); if(bDepth)glEnable(GL_DEPTH_TEST);
  if(bCull)glEnable(GL_CULL_FACE); if(bScis)glEnable(GL_SCISSOR_TEST);
}

UNITY_INTERFACE_EXPORT UnityRenderingEvent UNITY_INTERFACE_API hkGetRenderEventFunc(void){ return OnRenderEvent; }
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API hkSetTexture(int texId, int w, int h){ (void)w;(void)h; g_texId=(GLuint)texId; }
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API hkSetBgTexture(int texId){ g_bgTexId=(GLuint)texId; }
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API hkSetFlip(int f){ g_flip=f; }
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API hkSetBgFlip(int f){ g_bgFlip=f; }
UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API hkSetDim(float d){ g_dim=d; }

JNIEXPORT void JNICALL Java_com_radit_hkaux_HKAux_nativeSetSurface(JNIEnv* env, jclass c, jobject surface){
  (void)c;
  ANativeWindow* nw = surface ? ANativeWindow_fromSurface(env, surface) : 0;
  if(g_pending){ ANativeWindow_release(g_pending); }
  g_pending = nw; g_swap = 1;
  LOG("nativeSetSurface window=%p", nw);
}
JNIEXPORT void JNICALL Java_com_radit_hkaux_HKAux_nativeClearSurface(JNIEnv* env, jclass c){
  (void)env;(void)c;
  if(g_pending){ ANativeWindow_release(g_pending); g_pending=0; }
  g_swap = 1;
}
