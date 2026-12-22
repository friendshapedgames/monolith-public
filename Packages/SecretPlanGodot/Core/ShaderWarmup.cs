using System.Collections.Generic;
using System.Linq;
using Godot;
using SecretPlanCore.Core;

namespace SecretPlanGodot.Core;

/// <summary>
/// Godot only compiles a shader the first time something using it is drawn, which causes a hitch mid-game.
/// This draws an opt-in list of .gdshader files once in a hidden offscreen viewport so the compile happens at
/// launch instead. Intended to be called once from GameCore.
/// The list can also include scenes, whose GPUParticles2D/3D nodes get emitted offscreen, since
/// ParticleProcessMaterial (and the particle variant of the draw pass material) generate their own shaders.
/// The list is opt-in because crawling res:// for shaders was the bulk of the warmup's cost.
/// </summary>
public static class ShaderWarmup
{
    private const string ShaderExtension = ".gdshader";
    private static readonly string[] SceneExtensions = [".tscn", ".scn"];

    /// <summary>
    /// Properties not copied from a scene's particle node onto the warmup copy; the warmup positions it itself.
    /// </summary>
    private static readonly HashSet<string> SkippedParticleProperties =
    [
        "script", "transform", "position", "rotation", "rotation_degrees", "quaternion", "basis", "scale", "skew",
        "visible", "top_level"
    ];

    /// <summary>
    /// Draws each of the given shaders / particle scenes offscreen for a short time.
    /// </summary>
    /// <param name="host">Node to temporarily parent the offscreen viewport under.</param>
    /// <param name="paths">res:// paths of .gdshader files, and of scenes whose GPUParticles nodes should be warmed up.</param>
    /// <param name="lifetimeSeconds">How long the offscreen viewport stays around before being freed.</param>
    public static void WarmupAll(Node host, IEnumerable<string> paths, double lifetimeSeconds = 0.5)
    {
        PerfClamps.Start("shader_compilation");
        // Sort the project's shaders by the kind of geometry needed to draw them.
        var spatialShaders = new List<Shader>();
        var canvasItemShaders = new List<Shader>();
        var particleShaders = new List<Shader>();
        var particles3D = new List<GpuParticles3D>();
        var particles2D = new List<GpuParticles2D>();
        foreach (var path in paths)
        {
            // Scenes are only used for their particle nodes.
            if (SceneExtensions.Any(path.EndsWith))
            {
                CollectSceneParticles(path, particles3D, particles2D);
                continue;
            }

            if (!path.EndsWith(ShaderExtension))
            {
                LocalClient.Error($"Shader warmup doesn't know what to do with {path}");
                continue;
            }

            var shader = ResourceLoader.Load<Shader>(path);
            if (shader == null)
            {
                LocalClient.Error($"Shader warmup could not load {path}");
                continue;
            }

            switch (shader.GetMode())
            {
                case Shader.Mode.Spatial:
                    spatialShaders.Add(shader);
                    break;
                case Shader.Mode.CanvasItem:
                    canvasItemShaders.Add(shader);
                    break;
                case Shader.Mode.Particles:
                    particleShaders.Add(shader);
                    break;
                default:
                    // Sky / fog shaders need dedicated nodes to draw; not handled yet.
                    break;
            }
        }

        var has3DContent = spatialShaders.Count > 0 || particleShaders.Count > 0 || particles3D.Count > 0;
        if (!has3DContent && canvasItemShaders.Count == 0 && particles2D.Count == 0)
        {
            PerfClamps.End("shader_compilation");
            return;
        }

        LocalClient.Print(
            $"Warming up {spatialShaders.Count} spatial, {canvasItemShaders.Count} canvas_item, " +
            $"{particleShaders.Count} particle shader(s) and {particles3D.Count + particles2D.Count} particle node(s)");

        // A small offscreen viewport with its own 3D world, so warmup geometry never shows up on screen
        // and doesn't depend on whatever scene (or camera) is currently loaded.
        // UpdateMode.Always makes it render even though nothing displays its texture.
        var viewport = new SubViewport();
        viewport.Name = "ShaderWarmup";
        viewport.Size = new Vector2I(64, 64);
        viewport.OwnWorld3D = true;
        viewport.TransparentBg = true;
        viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Always;

        if (has3DContent)
        {
            AddCameraAndLight(viewport);
        }

        AddSpatialWarmup(viewport, spatialShaders);
        AddCanvasItemWarmup(viewport, canvasItemShaders);
        AddParticleShaderWarmup(viewport, particleShaders);
        AddParticleNodeWarmup(viewport, particles3D, particles2D);

        host.AddChild(viewport);
        host.GetTree().CreateTimer(lifetimeSeconds).Timeout += viewport.QueueFree;
        PerfClamps.End("shader_compilation");
    }

    /// <summary>
    /// Adds a camera and a shadow-casting light for the 3D warmup content.
    /// The light makes Godot also compile the lit and shadow-pass versions of each shader.
    /// </summary>
    private static void AddCameraAndLight(SubViewport viewport)
    {
        var camera = new Camera3D();
        camera.Current = true;
        viewport.AddChild(camera);

        var light = new DirectionalLight3D();
        light.ShadowEnabled = true;
        light.RotationDegrees = new Vector3(-45, 45, 0);
        viewport.AddChild(light);
    }

    /// <summary>
    /// Adds one quad per shader in front of the camera.
    /// </summary>
    private static void AddSpatialWarmup(SubViewport viewport, List<Shader> shaders)
    {
        var quad = new QuadMesh { Size = new Vector2(0.1f, 0.1f) };
        foreach (var shader in shaders)
        {
            var mesh = new MeshInstance3D();
            mesh.Mesh = quad;
            mesh.MaterialOverride = new ShaderMaterial { Shader = shader };
            // In the middle of the camera's view; overlapping is fine, each one still gets drawn.
            mesh.Position = new Vector3(0, 0, -1);
            viewport.AddChild(mesh);
        }
    }

    /// <summary>
    /// Adds one small rect per shader to the viewport's 2D canvas.
    /// </summary>
    private static void AddCanvasItemWarmup(SubViewport viewport, List<Shader> shaders)
    {
        foreach (var shader in shaders)
        {
            var rect = new ColorRect();
            rect.Size = new Vector2(8, 8);
            rect.MouseFilter = Control.MouseFilterEnum.Ignore;
            rect.Material = new ShaderMaterial { Shader = shader };
            viewport.AddChild(rect);
        }
    }

    /// <summary>
    /// Adds one emitting GPUParticles3D per particle-mode .gdshader, using it as the process material.
    /// </summary>
    private static void AddParticleShaderWarmup(SubViewport viewport, List<Shader> shaders)
    {
        var quad = new QuadMesh { Size = new Vector2(0.1f, 0.1f) };
        foreach (var shader in shaders)
        {
            var particles = new GpuParticles3D();
            particles.ProcessMaterial = new ShaderMaterial { Shader = shader };
            particles.DrawPass1 = quad;
            particles.Emitting = true;
            particles.Position = new Vector3(0, 0, -1);
            viewport.AddChild(particles);
        }
    }

    /// <summary>
    /// Adds the particle node copies gathered from scenes, emitting, where the camera / canvas can see them.
    /// </summary>
    private static void AddParticleNodeWarmup(SubViewport viewport, List<GpuParticles3D> particles3D,
        List<GpuParticles2D> particles2D)
    {
        foreach (var particles in particles3D)
        {
            particles.Position = new Vector3(0, 0, -1);
            particles.Emitting = true;
            viewport.AddChild(particles);
        }

        foreach (var particles in particles2D)
        {
            particles.Position = viewport.Size / 2;
            particles.Emitting = true;
            viewport.AddChild(particles);
        }
    }

    /// <summary>
    /// Builds a fresh (not in tree) copy of every GPUParticles node saved in the scene, by reading the
    /// scene's stored properties rather than instantiating it, so none of the scene's scripts run.
    /// </summary>
    /// <param name="path">res:// path of the scene.</param>
    /// <param name="particles3D">List that 3D particle copies are added to.</param>
    /// <param name="particles2D">List that 2D particle copies are added to.</param>
    private static void CollectSceneParticles(string path, List<GpuParticles3D> particles3D,
        List<GpuParticles2D> particles2D)
    {
        var scene = ResourceLoader.Load<PackedScene>(path);
        if (scene == null)
        {
            LocalClient.Error($"Shader warmup could not load {path}");
            return;
        }

        var state = scene.GetState();
        for (var nodeIndex = 0; nodeIndex < state.GetNodeCount(); nodeIndex++)
        {
            // Nodes that come from an instanced/inherited scene have an empty type here;
            // list that other scene too if its particles need warming up.
            Node copy;
            var type = state.GetNodeType(nodeIndex).ToString();
            if (type == "GPUParticles3D")
            {
                var particles = new GpuParticles3D();
                particles3D.Add(particles);
                copy = particles;
            }
            else if (type == "GPUParticles2D")
            {
                var particles = new GpuParticles2D();
                particles2D.Add(particles);
                copy = particles;
            }
            else
            {
                continue;
            }

            // Copy everything that affects how it draws (process material, draw passes, material override, etc.)
            for (var propertyIndex = 0; propertyIndex < state.GetNodePropertyCount(nodeIndex); propertyIndex++)
            {
                var propertyName = state.GetNodePropertyName(nodeIndex, propertyIndex);
                if (SkippedParticleProperties.Contains(propertyName.ToString()))
                {
                    continue;
                }

                copy.Set(propertyName, state.GetNodePropertyValue(nodeIndex, propertyIndex));
            }
        }
    }
}
