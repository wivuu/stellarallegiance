using System.Collections.Generic;

namespace StellarAllegiance.Shared
{
    // Poses that turn one hull GLB into another silhouette (ShipClassDef.ModelPose): where each named part of the mesh
    // goes, in its parent's frame. Drawing only: a posed hull still collides as the mesh was modelled.
    public static class ModelPoses
    {
        public readonly record struct Part(string Node, Vec3 Pos, Quat Rot);

        private static readonly Dictionary<string, Part[]> Poses = new()
        {
            // The Bomber's rack pods folded up onto its back.
            ["gunship"] =
            [
                new("arm_l", new Vec3(1.876f, 0.728f, 1.4f), new Quat(0f, 0f, 0.956305f, -0.292372f)),
                new("rack_l", new Vec3(1.966192f, 0.523438f, 1.35f), new Quat(0f, 0f, -0.955653f, -0.294496f)),
                new("arm_r", new Vec3(-1.876f, 0.728f, 1.4f), new Quat(0f, 0f, -0.956305f, -0.292372f)),
                new("rack_r", new Vec3(-1.966192f, 0.523438f, 1.35f), new Quat(0f, 0f, 0.955653f, -0.294496f)),
            ],
        };

        // The pose's parts; none for an empty or unknown name.
        public static IReadOnlyList<Part> Of(string pose) => Poses.TryGetValue(pose, out var parts) ? parts : [];
    }
}
