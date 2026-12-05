using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace NxRemotePlay.Client.Upscaling
{
    // Runs shader files written in mpv's user-shader ("hook") format, which is how Anime4K is published: a file is a list of passes,
    // each with //! directives (HOOK, BIND, SAVE, WIDTH, HEIGHT, COMPONENTS, WHEN) followed by a `vec4 hook()` function. Only the
    // part of the format those files use is supported: every pass hooks MAIN (the picture), reads bound textures through
    // NAME_tex / NAME_texOff / NAME_pos / NAME_size / NAME_pt, and writes a saved texture or a new MAIN.
    internal sealed class MpvHookShader : IDisposable
    {
        sealed class Pass
        {
            public string Description = "", Save = "MAIN", Width = "", Height = "", When = "", Code = "";
            public readonly List<string> Binds = new();
            public uint Program;
        }

        readonly string name;
        readonly List<Pass> passes = new();
        readonly Dictionary<string, GlApi.Target> textures = new();
        readonly List<GlApi.Target> free = new();
        GlApi.Target? lastInput;

        public MpvHookShader(string name, string source)
        {
            this.name = name;
            Pass? current = null;
            bool inCode = false;
            foreach (var raw in source.Replace("\r", "").Split('\n'))
            {
                if (raw.StartsWith("//!"))
                {
                    if (current is null || inCode) { current = new Pass(); passes.Add(current); inCode = false; }
                    var parts = raw[3..].Split(' ', 2, StringSplitOptions.TrimEntries);
                    string value = parts.Length > 1 ? parts[1] : "";
                    switch (parts[0])
                    {
                        case "DESC": current.Description = value; break;
                        case "BIND": current.Binds.Add(value); break;
                        case "SAVE": current.Save = value; break;
                        case "WIDTH": current.Width = value; break;
                        case "HEIGHT": current.Height = value; break;
                        case "WHEN": current.When = value; break;
                        case "HOOK": if (value != "MAIN") throw new Exception(name + ": a pass hooks " + value + ", only MAIN is supported"); break;
                        case "COMPONENTS": if (int.Parse(value, CultureInfo.InvariantCulture) > 4) throw new Exception(name + ": more than four components"); break;
                        default: throw new Exception(name + ": unsupported directive //!" + parts[0]);
                    }
                }
                else if (current is not null)
                {
                    inCode |= raw.Trim().Length > 0 && !raw.TrimStart().StartsWith("//");
                    if (inCode) current.Code += raw + "\n";
                }
            }
            if (passes.Count == 0) throw new Exception(name + ": no passes found");
        }

        public void Initialize()
        {
            foreach (var p in passes)
            {
                var sb = new StringBuilder("#version 400 compatibility\nuniform vec2 hookOutSize;\nvec2 hookPos = gl_FragCoord.xy / hookOutSize;\n");
                foreach (var bind in p.Binds.Distinct())
                {
                    string n = bind;
                    sb.Append($"uniform sampler2D {n}_raw;\nuniform vec2 {n}_size;\nuniform vec2 {n}_pt;\n");
                    sb.Append($"#define {n}_pos hookPos\n#define {n}_tex(p) texture({n}_raw, p)\n#define {n}_texOff(off) texture({n}_raw, hookPos + {n}_pt * vec2(off))\n");
                }
                if (p.Binds.Contains("HOOKED") && !p.Binds.Contains("MAIN")) throw new Exception(name + ": HOOKED without MAIN");
                sb.Append(p.Code).Append("\nout vec4 hookResult;\nvoid main() { hookResult = hook(); }\n");
                p.Program = GlApi.Link(GlApi.PassThroughVertex, sb.ToString(), name + " " + p.Description);
            }
        }

        // An mpv size or condition expression in reverse Polish notation: numbers, NAME.w / NAME.h, and + - * / > <.
        double Evaluate(string expression, int outputW, int outputH, Func<string, GlApi.Target?> lookup)
        {
            var stack = new Stack<double>();
            foreach (var token in expression.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                switch (token)
                {
                    case "+": case "-": case "*": case "/": case ">": case "<":
                        double b = stack.Pop(), a = stack.Pop();
                        stack.Push(token switch { "+" => a + b, "-" => a - b, "*" => a * b, "/" => a / b, ">" => a > b ? 1 : 0, _ => a < b ? 1 : 0 });
                        break;
                    default:
                        if (token.EndsWith(".w") || token.EndsWith(".h"))
                        {
                            string n = token[..^2];
                            bool width = token.EndsWith(".w");
                            if (n == "OUTPUT") stack.Push(width ? outputW : outputH);
                            else
                            {
                                var t = lookup(n) ?? throw new Exception(name + ": size of unknown texture " + n);
                                stack.Push(width ? t.Width : t.Height);
                            }
                        }
                        else stack.Push(double.Parse(token, CultureInfo.InvariantCulture));
                        break;
                }
            }
            return stack.Pop();
        }

        GlApi.Target Take()
        {
            if (free.Count == 0) return new GlApi.Target();
            var t = free[^1];
            free.RemoveAt(free.Count - 1);
            return t;
        }

        // Runs every pass on `input` (the picture at its own size) and returns the texture that ends up as MAIN. `input` is only
        // read. The result is owned by this object and stays valid until the next Run.
        public GlApi.Target Run(GlApi.Target input, int outputW, int outputH, uint framebuffer)
        {
            if (textures.TryGetValue("MAIN", out var previousMain) && !ReferenceEquals(previousMain, input)) free.Add(previousMain);
            textures["MAIN"] = lastInput = input;
            GlApi.Target? Lookup(string n) => textures.TryGetValue(n, out var t) ? t : null;
            foreach (var p in passes)
            {
                if (p.When.Length > 0 && Evaluate(p.When, outputW, outputH, Lookup) == 0) continue;
                var main = textures["MAIN"];
                int w = p.Width.Length > 0 ? (int)Math.Round(Evaluate(p.Width, outputW, outputH, Lookup)) : main.Width;
                int h = p.Height.Length > 0 ? (int)Math.Round(Evaluate(p.Height, outputW, outputH, Lookup)) : main.Height;
                // a pass cannot write the texture it reads: MAIN (never `input`) and a texture the pass binds itself are written to a
                // free one, which then takes the name; the old texture goes back to the free list
                bool replace = p.Save == "MAIN" || p.Binds.Contains(p.Save);
                textures.TryGetValue(p.Save, out var existing);
                var target = replace || existing is null ? Take() : existing;
                GlApi.Ensure(target, w, h);
                GlApi.Filter(target.Texture, linear: true);
                GlApi.RenderInto(framebuffer, target);
                GlApi.UseProgram(p.Program);
                GlApi.Uniform(GlApi.LocOrMissing(p.Program, "hookOutSize"), w, h);
                var bound = p.Binds.Distinct().Select(bind => (bind, texture: Lookup(bind == "HOOKED" ? "MAIN" : bind) ?? throw new Exception(name + ": " + p.Description + " reads " + bind + " before it is made"))).ToList();
                foreach (var (_, texture) in bound) GlApi.Filter(texture.Texture, linear: true);   // Filter binds on unit 0, so it is done before the real bindings
                int unit = 0;
                foreach (var (bind, t) in bound)
                {
                    GlApi.BindTexture(unit, t.Texture);
                    GlApi.Uniform(GlApi.LocOrMissing(p.Program, bind + "_raw"), unit);
                    GlApi.Uniform(GlApi.LocOrMissing(p.Program, bind + "_size"), t.Width, t.Height);
                    GlApi.Uniform(GlApi.LocOrMissing(p.Program, bind + "_pt"), 1f / t.Width, 1f / t.Height);
                    unit++;
                }
                GlApi.FullScreenQuad();
                if (replace && existing is not null && !ReferenceEquals(existing, input)) free.Add(existing);
                textures[p.Save] = target;
            }
            return textures["MAIN"];
        }

        public void Dispose()
        {
            foreach (var p in passes) { GlApi.DeleteProgram(p.Program); p.Program = 0; }
            foreach (var t in textures.Values.Concat(free).Distinct()) if (!ReferenceEquals(t, lastInput)) GlApi.Release(t);   // the input belongs to the engine
            textures.Clear();
            free.Clear();
        }
    }
}
