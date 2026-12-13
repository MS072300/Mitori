using System.Text.RegularExpressions;
using static Mitori.Localization.Text;

namespace Mitori.Analyzer.Smells;

/// <summary>
/// ファイル名の打ち間違いを見つけるための単語の表。プロジェクトの単語（クラス名・関数名・ファイル名）と、組み込みの単語表（グラフィックス・ゲームの用語）。
/// </summary>
/// <remarks>
/// 6 文字以上で 1 文字だけ違う（入れ替え・抜け・足し）ものを候補にする。数字の違い（Enemy1・Enemy2）・大文字小文字だけの違い・
/// 複数形（Player・Players）は、打ち間違いではないので候補にしない。
/// </remarks>
internal sealed class Vocabulary
{
    private const int MinLength = 6;

    private static readonly Regex WordPattern = new(@"[A-Z]?[a-z]+|[A-Z]+(?![a-z])", RegexOptions.Compiled);

    // グラフィックス・ゲームでよく使う英単語（ファイル名・クラス名に出てくるもの）。小文字で書く。
    private static readonly string[] BuiltIn =
    {
        "lighting", "light", "lights", "object", "objects", "texture", "textures", "shader", "shaders", "particle", "particles", "material", "materials",
        "vertex", "vertices", "matrix", "matrices", "vector", "vectors", "sprite", "sprites", "camera", "cameras", "model", "models", "player", "enemy",
        "enemies", "collision", "collider", "manager", "common", "scene", "scenes", "effect", "effects", "animation", "animator", "skeleton", "skinning",
        "render", "renderer", "rendering", "pipeline", "buffer", "buffers", "resource", "resources", "descriptor", "command", "commands", "device",
        "swapchain", "window", "input", "keyboard", "controller", "gamepad", "audio", "sound", "sounds", "music", "volume", "transform", "transforms",
        "position", "rotation", "scale", "quaternion", "physics", "rigidbody", "gravity", "velocity", "acceleration", "direction", "projection",
        "perspective", "orthographic", "viewport", "graphics", "geometry", "primitive", "triangle", "rectangle", "circle", "sphere", "plane", "cube",
        "terrain", "skybox", "shadow", "shadows", "ambient", "diffuse", "specular", "normal", "normals", "tangent", "bitangent", "emissive", "roughness",
        "metallic", "occlusion", "reflection", "refraction", "postprocess", "postEffect", "bloom", "blur", "gaussian", "outline", "dissolve", "fade",
        "transition", "title", "result", "clear", "gameover", "tutorial", "stage", "level", "editor", "debug", "release", "utility", "utilities",
        "helper", "helpers", "logger", "string", "strings", "convert", "converter", "loader", "parser", "reader", "writer", "factory", "framework",
        "engine", "application", "system", "systems", "component", "components", "entity", "entities", "behavior", "behaviour", "state", "states",
        "machine", "timer", "random", "math", "mathematics", "function", "functions", "global", "variables", "config", "configuration", "setting",
        "settings", "constant", "constants", "structure", "struct", "header", "source", "texture2d", "rootsignature", "signature", "compile",
        "compiler", "dxcompiler", "heap", "fence", "allocator", "barrier", "upload", "readback", "constantbuffer", "structured", "instancing",
        "instance", "instances", "emitter", "field", "boss", "bullet", "bullets", "weapon", "attack", "damage", "health", "score", "ranking", "fireworks",
        "firework", "preset", "presets", "show", "explosion", "trail", "ribbon", "billboard", "background", "foreground", "object3d", "sprite2d",
        "mesh", "meshes", "skin", "bone", "bones", "joint", "joints", "keyframe", "curve", "spline", "follow", "railcamera", "line", "lines", "grid",
        "gizmo", "imgui", "directx", "direct3d", "dxgi", "winapp", "windows", "crash", "handler", "dump", "dumps", "memory", "leak", "checker",
    };

    private readonly Dictionary<string, int> identifiers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> words = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> builtIn = new(BuiltIn, StringComparer.OrdinalIgnoreCase);

    /// <param name="names">プロジェクトのクラス名・関数名・ファイル名（拡張子なし）。</param>
    public Vocabulary(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (name.Length == 0)
            {
                continue;
            }

            identifiers[name] = identifiers.GetValueOrDefault(name) + 1;
            foreach (var word in Words(name))
            {
                words[word] = words.GetValueOrDefault(word) + 1;
            }
        }
    }

    public static IEnumerable<string> Words(string name) =>
        WordPattern.Matches(name).Select(m => m.Value).Where(w => w.Length >= 2);

    /// <summary>名前全体の打ち間違いの候補（Objec3d → Object3d）。プロジェクトで 2 回以上使っている名前に限る。</summary>
    public (string Word, string Source)? SuggestName(string name, IReadOnlyDictionary<string, int> fileNames)
    {
        if (identifiers.GetValueOrDefault(name) + fileNames.GetValueOrDefault(name) >= 2)
        {
            return null;
        }

        // クラス名・関数名・ほかのファイル名（Object3d.h・Object3d.cpp・Object3d.VS.hlsl なら 3 回）を合わせて数える。
        (string Word, int Count)? best = null;
        foreach (var candidate in identifiers.Keys.Concat(fileNames.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var count = identifiers.GetValueOrDefault(candidate) + fileNames.GetValueOrDefault(candidate);
            if (count >= 2 && candidate.Length >= MinLength && IsTypo(name, candidate) && (best is null || count > best.Value.Count))
            {
                best = (candidate, count);
            }
        }

        return best is { } b ? (b.Word, F($"プロジェクトで {b.Count} 回使っている名前 {b.Word} と 1 文字だけ違う")) : null;
    }

    /// <summary>単語の打ち間違いの候補（Lihting → Lighting）。</summary>
    public (string Word, string Source)? SuggestWord(string word)
    {
        if (word.Length < MinLength || builtIn.Contains(word) || words.GetValueOrDefault(word) >= 2)
        {
            return null;
        }

        foreach (var candidate in BuiltIn)
        {
            if (candidate.Length >= MinLength && IsTypo(word, candidate))
            {
                return (Capitalize(candidate, word), F($"よく使う英単語 {Capitalize(candidate, word)} と 1 文字だけ違う"));
            }
        }

        (string Word, int Count)? best = null;
        foreach (var (candidate, count) in words)
        {
            if (count >= 3 && candidate.Length >= MinLength && IsTypo(word, candidate) && (best is null || count > best.Value.Count))
            {
                best = (candidate, count);
            }
        }

        return best is { } b ? (b.Word, F($"プロジェクトで {b.Count} 回使っている単語 {b.Word} と 1 文字だけ違う")) : null;
    }

    private static string Capitalize(string candidate, string like) =>
        like.Length > 0 && char.IsUpper(like[0]) ? char.ToUpperInvariant(candidate[0]) + candidate[1..] : candidate;

    /// <summary>1 文字だけ違う（数字・大文字小文字・複数形の違いは除く）。</summary>
    public static bool IsTypo(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var x = a.ToLowerInvariant();
        var y = b.ToLowerInvariant();
        if (x + "s" == y || y + "s" == x || x + "es" == y || y + "es" == x)
        {
            return false;
        }

        if (Math.Abs(x.Length - y.Length) > 1)
        {
            return false;
        }

        if (x.Length == y.Length)
        {
            var diff = Enumerable.Range(0, x.Length).Where(i => x[i] != y[i]).ToList();
            if (diff.Count == 1)
            {
                return !char.IsDigit(x[diff[0]]) && !char.IsDigit(y[diff[0]]);
            }

            // 隣どうしの入れ替え（Ojbect → Object）。
            return diff.Count == 2 && diff[1] == diff[0] + 1 && x[diff[0]] == y[diff[1]] && x[diff[1]] == y[diff[0]];
        }

        var (shorter, longer) = x.Length < y.Length ? (x, y) : (y, x);

        // 片方がもう片方の頭か終わりにあるだけ（Direct と DirectX）は、別の単語の一部。
        if (longer.StartsWith(shorter, StringComparison.Ordinal) || longer.EndsWith(shorter, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < longer.Length; i++)
        {
            if (longer.Remove(i, 1) == shorter)
            {
                return !char.IsDigit(longer[i]);
            }
        }

        return false;
    }
}
