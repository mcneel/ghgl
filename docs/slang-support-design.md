# Adding Slang shading-language support to ghgl

Design / implementation plan. No code has been changed yet.

## Decisions this plan is built on

- **Compile target:** Slang is cross-compiled to GPU-ready code. ghgl consumes the **GLSL** target and reuses the existing OpenGL backend (`glShaderSource` / `glCompileShader` / `glLinkProgram`) unchanged. The native routine is **multi-target** (GLSL, HLSL, SPIR-V) so other Rhino consumers — e.g. the Windows D3D display pipeline — can request HLSL from the same service; ghgl simply asks for GLSL.
- **Reflection:** obtained from Slang's core reflection API at the **composed/linked program level** (not per stage), with target-appropriate binding info baked into the result.
- **Compiler host:** A **new Rhino native SDK routine** wraps `libslang` inside RhinoCore. ghgl calls it by P/Invoke, exactly like the existing `RhTexture2d*` functions. ghgl ships no Slang binaries.
- **Authoring scope:** **Per-stage, 1:1** with today. The six-pane editor stays; each pane now holds either GLSL (as today) or a single Slang stage with a known entry point.
- **Deliverable:** this document.

## How ghgl works today (the parts that matter)

`GLSLViewModel` owns an array of six `Shader` objects, one per `ShaderType` (`TransformFeedbackVertex, Vertex, Geometry, TessellationControl, TessellationEval, Fragment`). Each `Shader` holds a GLSL source string.

`Shader.Compile()` optionally runs glslify (`#pragma glslify:` → external HTTP service), then hands the GLSL straight to OpenGL via `glCreateShader` / `glShaderSource` / `glCompileShader`, capturing the info-log into `CompileError`s. `GLSLViewModel.CompileProgram()` compiles all stages, requires at least a vertex and fragment stage, attaches, and links.

Two facts constrain everything downstream:

1. **Uniforms are set by name.** `BuiltIn.cs` and the uniform-binding code call `glGetUniformLocation(program, name)` then `glUniform*`. The generated GLSL must therefore expose ordinary global `uniform` variables with the *same names the author wrote* — not a Slang-style uniform block / constant buffer with mangled member names.
2. **Vertex attributes use fixed locations.** The built-in shaders use `layout(location = 0) in vec3 _meshVertex;` etc., and ghgl matches mesh data to attributes by name (`TryGetAttributeType`). Generated GLSL must preserve attribute names and (ideally) explicit locations.

Reflection today is naive string scanning: `Shader.ParseUniformsAndAttributes()` reads lines starting with `uniform` / attribute declarations to build `UniformDescription` / `AttributeDescription`. Target GLSL is `#version 330`.

The editor (`ShaderEditorControl`) is a Monaco-style control (`Ed.Eto.Ed`); it calls `SetLanguageAsync("glsl")`. Serialization is `GLSLViewModel.Write/Read` over `GH_IO` keyed strings.

## Native SDK routine(s) to add in Rhino

Follow the existing `RhTexture2d*` pattern: C-style exports from `RhinoCore.dll` (Windows) / `__Internal` (Mac), P/Invoked from ghgl. `libslang` is statically or dynamically linked into the core; the wrapper translates a request into a Slang compile request and returns generated GLSL plus reflection JSON.

The routine is **target-parameterized** and **program-oriented**: callers add one or more entry points (each with a stage), pick a target, compile, and then read back per-stage generated source plus one program-level reflection blob. ghgl passes its stages with `target = GLSL`; a D3D consumer would pass the same stages with `target = HLSL`.

Proposed C API (names illustrative — match Rhino's `Rh`-prefix conventions):

```c
typedef enum {
    RhSlangTarget_Glsl  = 0,
    RhSlangTarget_Hlsl  = 1,
    RhSlangTarget_SpirV = 2
} RhSlangTarget;

// Create a compile request. profile examples: "glsl_330", "glsl_450",
// "sm_5_1" (HLSL). For SPIR-V, target=SpirV with a glsl_* or sm_* profile.
RH_C_FUNCTION void* RhSlangRequestCreate(RhSlangTarget target, const char* profile);

// Add one entry point.
//   slangSource : null-terminated UTF-8 Slang source for this stage
//   entryPoint  : entry point name (e.g. "main")
//   stage       : 0..5 matching ghgl ShaderType ordering
RH_C_FUNCTION void RhSlangRequestAddEntryPoint(
    void* request, const char* slangSource, const char* entryPoint, int stage);

// Compose + link all entry points, then generate code + reflection.
// Returns an opaque result handle (never null); caller must free both
// the request and the result.
RH_C_FUNCTION void* RhSlangRequestCompile(void* request);
RH_C_FUNCTION void  RhSlangRequestDelete(void* request);

// Result accessors:
RH_C_FUNCTION bool        RhSlangResultSuccess(void* result);
RH_C_FUNCTION const char* RhSlangResultStageCode(void* result, int stage); // generated source for that stage, or null
RH_C_FUNCTION const char* RhSlangResultDiagnostics(void* result);          // compiler log text
RH_C_FUNCTION const char* RhSlangResultReflectionJson(void* result);       // program-level, see schema below
RH_C_FUNCTION void        RhSlangResultDelete(void* result);

// Version string for diagnostics / feature gating.
RH_C_FUNCTION const char* RhSlangVersion();
```

(A thin convenience wrapper that compiles a single entry point in one call can sit on top of this for simple callers, but the program-oriented shape is the primitive because reflection must be computed over the linked program.)

Notes for the native side:

- Use the Slang compilation API: `slang::createGlobalSession` → `ISession` (configured with the requested target/profile) → load source as a module → find entry points → `composeType`/`createCompositeComponentType` over **all** the request's entry points → `link` → `getEntryPointCode(i, ...)` per stage and `getLayout()` once for reflection. Map `RhSlangTarget` to `SLANG_GLSL` / `SLANG_HLSL` / `SLANG_SPIRV`.
- **Force OpenGL-friendly GLSL output.** For the GLSL target, request that global `uniform` parameters emit as legacy GLSL `uniform` globals rather than a `std140` block, so ghgl's by-name `glGetUniformLocation` keeps working. If the GLSL target can only emit a uniform block, the reflection JSON (below) carries enough binding info that ghgl can switch to UBO-based binding — the main compatibility fork to validate in the spike.
- **Reflection is program-level and target-aware.** Slang lays out bindings across the whole linked program, and binding categories differ by target — GLSL yields uniform offsets, varying `location`s, and sampler binding indices; HLSL yields `register` bindings (`b#`/`t#`/`s#`/`u#`). Compute reflection from the linked program's layout and emit categories appropriate to the request's target. If the same Slang is compiled to both GLSL and HLSL, run two requests (or extend the result to hold per-target reflection).
- Returning a handle + accessor functions (rather than out-params) avoids fragile cross-language string-buffer marshalling and matches how a result object naturally holds several strings.
- Thread-affinity: compilation can run on any thread; keep the global session cached in the core for performance.

### Reflection JSON schema (native → ghgl)

Slang's reflection API (`ShaderReflection` / `ProgramLayout`) gives parameter names, types, categories, and binding indices over the linked program. Emit a small stable JSON the managed side can map directly to `UniformDescription` / `AttributeDescription`. The blob is computed once per program and tagged with the target so the consumer knows how to read the binding fields:

```json
{
  "target": "glsl",
  "uniforms": [
    { "name": "_worldToClip", "type": "mat4", "arrayLength": 0, "location": 3 }
  ],
  "attributes": [
    { "name": "_meshVertex", "type": "vec3", "location": 0 }
  ],
  "samplers": [
    { "name": "_texture0", "type": "sampler2D", "binding": 0 }
  ],
  "stages": ["vertex", "fragment"]
}
```

- For `"target": "glsl"`, binding fields are GLSL semantics: `location` for varyings/uniforms, `binding` for samplers/textures, plus `offset` if a uniform lands in a block.
- For `"target": "hlsl"`, samplers/textures/buffers instead carry `register` and `space` (e.g. `"register": "t0"`), and constants carry their cbuffer + byte offset. The `type` field holds the target's type spelling.

ghgl reads the `glsl` form and drops string-scanning for Slang stages, getting exact types, array lengths, and locations.

### Distribution / native dependencies

You do **not** ship the full Slang release bundle. Generating GLSL/HLSL *source* and doing reflection are all core-library features, so the requirement is just the Slang core library:

- **`slang.dll`** (`libslang.so` / `.dylib`) — the core compiler + reflection API. Required. Static-linking it into RhinoCore is the cleanest option and ships zero extra binaries (avoids DLL load-order clashes with, e.g., a Vulkan-SDK copy of Slang).
- **`slang-glslang.dll`** — only needed for SPIR-V via glslang. Not needed for GLSL/HLSL source output; confirm whether the chosen SPIR-V path needs it during the spike.

Not needed for this use case and explicitly **not** shipped: `slangc.exe` (CLI), `slang-rt.dll` (CPU/host runtime), `slang-llvm.dll` (CPU target, large), `gfx.dll`/slang-gfx (Slang's own graphics layer — Rhino drives its own GL/D3D). Compiling HLSL further down to DXIL/DXBC would add DXC (`dxcompiler.dll` + `dxil.dll`), but emitting HLSL *source* does not.

ghgl gates the Slang option on `RhSlangVersion()` succeeding and degrades to GLSL-only if the routine is absent (older Rhino without the SDK addition).

## ghgl changes, file by file

### 1. `src/SlangCompiler.cs` (new) — managed P/Invoke wrapper

Mirror `Rhino7NativeMethods.cs`: `WindowsMethods`/`MacMethods` nested classes with `[DllImport]`s for the functions above, plus a public facade. Expose a program-oriented call plus a single-stage convenience overload:

```csharp
enum SlangTarget { Glsl = 0, Hlsl = 1, SpirV = 2 }

class SlangCompileResult
{
    public bool Success;
    public IDictionary<ShaderType, string> StageCode; // generated source per stage
    public IReadOnlyList<CompileError> Errors;
    public string ReflectionJson;                      // program-level
}

// Program-oriented primitive: compile a set of (stage, source, entryPoint).
static SlangCompileResult Compile(
    IEnumerable<(ShaderType stage, string source, string entryPoint)> stages,
    SlangTarget target = SlangTarget.Glsl,
    string profile = "glsl_330");

// Convenience for ghgl's independent-pane model: one stage = a one-entry-point program.
static SlangCompileResult CompileStage(
    string slangSource, string entryPoint, ShaderType stage,
    SlangTarget target = SlangTarget.Glsl, string profile = "glsl_330");
```

The facade builds a request (`RhSlangRequestCreate` → `RhSlangRequestAddEntryPoint` per stage → `RhSlangRequestCompile`), copies the strings into managed memory, parses diagnostics into `CompileError`s, and always calls `RhSlangRequestDelete` + `RhSlangResultDelete`. Marshal strings as UTF-8.

Because ghgl's six panes are *independent* Slang sources (per-stage 1:1), ghgl uses `CompileStage` — each stage is a one-entry-point program. Reflection therefore comes back per stage, which fits ghgl's existing merge-by-name model (`TryGetUniformType`/`TryGetAttributeType` already iterate all shaders). The trade-off: cross-stage binding consistency relies on matching uniform/attribute names across panes (true today for GLSL too) rather than on a single program layout. The program-oriented `Compile` primitive remains available for callers who author all stages in one source.

### 2. `src/Shader.cs` — add a language and branch in `Compile()`

Add a `ShaderLanguage` enum (`Glsl`, `Slang`) and a `Language` property on `Shader` (or carry it from the view model — see §3). At the top of `Compile()`:

```csharp
string processedCode = Code;
if (Language == ShaderLanguage.Slang)
{
    var result = SlangCompiler.CompileStage(Code, EntryPointFor(ShaderType), ShaderType, SlangTarget.Glsl, "glsl_330");
    if (!result.Success) { _compileErrors.AddRange(result.Errors); ShaderId = 0; return false; }
    processedCode = result.StageCode[ShaderType];
    _slangReflection = result.ReflectionJson; // cache for ParseUniformsAndAttributes
}
else if (Code.Contains("#pragma glslify:"))
{
    processedCode = GlslifyPackage.GlslifyCode(Code);
}
// ... unchanged: glCreateShader / glShaderSource(processedCode) / glCompileShader ...
```

The OpenGL portion is untouched — it still compiles GLSL. Cache the generated GLSL alongside `ShaderId` so it isn't recompiled every frame (the existing `ShaderId != 0` guard already gives this).

`EntryPointFor` returns the agreed per-stage entry-point name. Simplest convention: default `"main"` for every stage, overridable later. (Slang requires an explicit entry point; `"main"` works if the author names their function `main`, otherwise expose a per-stage entry-point field in a later phase.)

### 3. `src/GLSLViewModel.cs` — language state, reflection, serialization

- **Language state.** Add a program-level `ShaderLanguage Language { get; set; } = ShaderLanguage.Glsl;` and propagate it to each `Shader` (per-stage 1:1 means one language for the component is enough for v1; per-stage mixing can come later without breaking the file format). Setting it invalidates `ProgramId` like other code changes.
- **Reflection.** In `Shader.ParseUniformsAndAttributes()`, when `Language == Slang` and `_slangReflection` is present, deserialize the JSON into `UniformDescription` / `AttributeDescription` (with real `Location`/`ArrayLength`) instead of string-scanning. GLSL path is unchanged. `TryGetUniformType` / `TryGetAttributeType` then work as-is.
- **Serialization.** In `Write`, add `writer.SetInt32("ShaderLanguage", (int)Language);`. In `Read`, `Language = reader.TryGetInt32("ShaderLanguage", ref i) ? (ShaderLanguage)i : ShaderLanguage.Glsl;` — absence defaults to GLSL, so every existing definition keeps loading exactly as before.

### 4. `src/ShaderEditorControl.cs` + `src/GLSLEditorDialog.cs` — editor UX

- Call `SetLanguageAsync("slang")` when the component is in Slang mode. Register a Slang Monaco language (Slang is close to HLSL — reusing/aliasing an HLSL grammar is a pragmatic first cut for highlighting). Falls back to `"glsl"` otherwise.
- Add a UI affordance to switch a component between GLSL and Slang (menu item or toggle in `GLSLEditorDialog`). Update the dialog title (`"GLSL Shader"` → language-aware).
- **glslify is GLSL-only.** Hide/disable the "Insert Function (glslify)" menu and the `#pragma glslify` save-time processing when in Slang mode.
- Error marking already routes `CompileError`s back to the editor; Slang diagnostics flow through the same `CompileErrors` list. (Line-number mapping is a known weak spot today and stays a follow-up.)

### 5. `src/GLBuiltInShader.cs`, `GLMeshShaderComponent.cs`, `GLShaderComponent.cs`

No change required for v1 — these define built-in GLSL sources and default to `ShaderLanguage.Glsl`. Optionally later: ship Slang equivalents of the built-in samples.

## End-to-end data flow (Slang mode)

```
Author types Slang in a pane
        │
        ▼
GLSLViewModel.SetCode → Shader.Code (Language = Slang)
        │  (debounced compile timer, as today)
        ▼
Shader.Compile()
        │  SlangCompiler.CompileToGlsl(code, entryPoint, stage, 330)
        ▼
  P/Invoke  ──►  RhinoCore: libslang  ──►  GLSL string + reflection JSON + diagnostics
        │
        ▼
glShaderSource(generatedGlsl) → glCompileShader   (unchanged OpenGL path)
        │
        ▼
CompileProgram(): attach + link all stages (unchanged)
        │
        ▼
ParseUniformsAndAttributes(): build Uniform/Attribute descriptions from reflection JSON
        │
        ▼
BuiltIn / uniform binding: glGetUniformLocation(name) + glUniform*  (unchanged)
```

The only genuinely new arrows are the P/Invoke into RhinoCore and the reflection-JSON parse; everything below `glShaderSource` is the existing pipeline.

## Key risks & mitigations

- **Uniform binding mismatch (highest risk).** Slang prefers to pack global `uniform`s into a constant buffer; ghgl sets uniforms by name with `glUniform*`. Mitigation: configure the native compile to emit legacy GLSL `uniform` globals; verify generated GLSL in the spike. If a UBO is unavoidable, use the reflection JSON (offsets/bindings) to switch the affected uniforms to UBO updates — a larger change, so prove the simple path first.
- **Attribute names/locations.** Confirm cross-compiled vertex inputs keep author names and explicit `layout(location=…)` so mesh-data binding (`_meshVertex`, `_meshNormal`, …) still matches. Reflection `location` is the fallback source of truth.
- **GLSL version/profile parity.** ghgl assumes `#version 330`. Ensure the Slang GLSL target emits compatible output (no features requiring a higher version unless ghgl's `#version` is bumped consistently).
- **Entry points.** Slang needs a named entry point; GLSL assumes `main`. v1 convention: author names the stage function `main`. Add per-stage entry-point fields only if needed.
- **Distribution & versioning.** libslang must be present in the RhinoCore build for the targeted Rhino version; ghgl should gate the Slang option on `RhSlangVersion()` succeeding (and degrade gracefully to GLSL-only if the routine is absent, e.g. older Rhino).
- **Cross-platform.** Provide both Windows (`RhinoCore.dll`) and Mac (`__Internal`) exports, matching the existing dual `WindowsMethods`/`MacMethods` split.

## Suggested phasing

1. **Native spike:** add `RhSlangRequestCreate/AddEntryPoint/Compile` (+ result accessors) in Rhino; from a throwaway console/test, compile a trivial Slang vertex+fragment to GLSL and inspect the generated source to settle the uniform-emission question. Smoke-test the HLSL target and a reflection dump from the same request while you're in there.
2. **ghgl plumbing:** `SlangCompiler.cs`, `ShaderLanguage` enum, `Shader.Compile()` branch, serialization. Hard-code entry point `main`, GLSL path untouched. Get one Slang vertex+fragment rendering.
3. **Reflection:** wire reflection JSON into `ParseUniformsAndAttributes`; confirm uniforms/attributes resolve and a built-in uniform (e.g. world-to-clip matrix) drives the shader.
4. **Editor UX:** language toggle, Slang syntax highlighting, glslify gating, title/diagnostic polish.
5. **Hardening:** version gating/fallback, Mac path, error line-number mapping, sample Slang shaders.

## Verification plan

- Native: unit-compile known-good and known-bad Slang; assert diagnostics surface on failure.
- ghgl: a GLSL regression pass (existing sample definitions still load and render unchanged, since `ShaderLanguage` defaults to GLSL) plus a Slang sample that exercises a built-in uniform, a custom uniform, a sampler, and mesh attributes.
- Round-trip a saved `.gh` file containing a Slang component to confirm serialization.

---

### Open questions for Steve

- Confirm Slang can be (and is allowed to be) linked into RhinoCore for the Rhino version you're targeting, and which version that is. Static vs dynamic link preference?
- Beyond ghgl's GLSL use, which HLSL consumer(s) drive the multi-target requirement (D3D display pipeline, export, something else)? That decides whether the result object needs to hold per-target reflection simultaneously or one target per request is enough.
- Are you happy with the **request + result handle** native API shape, or do you prefer fixed out-buffers / a single JSON blob return?
- For v1, is "entry point must be named `main`" acceptable, or do you want per-stage entry-point fields from the start?
- Program-level language toggle for v1 (vs. per-stage mixing) — acceptable?
