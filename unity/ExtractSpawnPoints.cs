// Place this file in your Unity project under Assets/Editor/
// Then run: Tools > Extract Spawn Points
// Output: <YourUnityProject>/spawn_points.json

#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

public class ExtractSpawnPoints : EditorWindow
{
    private static readonly string[] SpawnNames = new[]
    {
        "RHBatterSpawn", "CatcherSpawn", "UmpireSpawn", "LHBatterSpawn",
        "FirstBaseSpawn", "SecondBaseSpawn", "ShortStopSpawn", "ThirdBaseSpawn",
        "PitcherSpawn",
        "RedBench1", "RedBench2", "RedBench3", "RedBench4",
        "RedBench5", "RedBench6", "RedBench7", "RedBench8",
        "BlueBench1", "BlueBench2", "BlueBench3", "BlueBench4",
        "BlueBench5", "BlueBench6", "BlueBench7", "BlueBench8",
        "LeftFieldSpawn", "CenterFleldSpawn", "RightFieldSpawn",
        "FirstBase", "SecondBase", "ThirdBase", "HomeBase",
    };

    [MenuItem("Tools/Extract Spawn Points")]
    public static void Extract()
    {
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine("  \"spawns\": [");

        int found = 0;
        int total = SpawnNames.Length;

        for (int i = 0; i < total; i++)
        {
            string name = SpawnNames[i];
            GameObject go = GameObject.Find(name);

            if (go == null)
            {
                Debug.LogWarning($"[ExtractSpawnPoints] Not found: {name}");
                continue;
            }

            Transform t = go.transform;
            Vector3 pos = t.position;
            Quaternion rot = t.rotation;
            Vector3 euler = t.eulerAngles;
            Vector3 scale = t.localScale;

            bool last = (i == total - 1);
            string comma = last ? "" : ",";

            sb.AppendLine($"    {{");
            sb.AppendLine($"      \"name\": \"{name}\",");
            sb.AppendLine($"      \"position\": {{ \"x\": {pos.x:F4}, \"y\": {pos.y:F4}, \"z\": {pos.z:F4} }},");
            sb.AppendLine($"      \"rotation\": {{ \"x\": {rot.x:F6}, \"y\": {rot.y:F6}, \"z\": {rot.z:F6}, \"w\": {rot.w:F6} }},");
            sb.AppendLine($"      \"eulerAngles\": {{ \"x\": {euler.x:F4}, \"y\": {euler.y:F4}, \"z\": {euler.z:F4} }},");
            sb.AppendLine($"      \"scale\": {{ \"x\": {scale.x:F4}, \"y\": {scale.y:F4}, \"z\": {scale.z:F4} }}");
            sb.AppendLine($"    }}{comma}");

            found++;
        }

        sb.AppendLine("  ]");
        sb.AppendLine("}");

        string outputPath = Path.Combine(Application.dataPath, "../spawn_points.json");
        File.WriteAllText(outputPath, sb.ToString());

        Debug.Log($"[ExtractSpawnPoints] Done. Found {found}/{total} objects. Written to: {outputPath}");
        EditorUtility.DisplayDialog("Extract Spawn Points", $"Found {found}/{total} objects.\nWritten to:\n{outputPath}", "OK");
    }
}
#endif
