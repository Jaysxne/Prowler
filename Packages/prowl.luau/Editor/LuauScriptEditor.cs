// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Luau;

namespace Prowl.Editor.Inspector;

/// <summary>Inspector for <see cref="LuauScript"/>: the script, and the properties it lists.</summary>
[CustomEditor(typeof(LuauScript))]
public sealed class LuauScriptEditor : CustomEditor
{
    public override void OnGUI(Paper paper, string id, object target)
    {
        var script = (LuauScript)target;
        PropertyGridUtils.DrawField(paper, $"{id}_script", "Script", typeof(LuauScriptAsset), script.Script, value =>
        {
            Undo.RecordObject(script, "Change Script");
            script.Script = value as LuauScriptAsset;
        });

        if (script.Script.IsNotValid()) return;
        LuauScriptAsset asset = script.Script!;

        string problem = asset.Error.Length > 0 ? asset.Error : asset.PropertyError;
        if (problem.Length > 0) Origami.Label(paper, $"{id}_error", problem).Warning().Show();

        foreach (LuauProperty property in asset.Properties)
        {
            if (property.Type is not { } type) continue;

            // While it runs, a script can put anything in a field, whatever its property started as.
            object? value = script.Get(property.Name);
            if (value != null && !type.IsInstanceOfType(value)) value = property.Default;
            PropertyGridUtils.DrawField(paper, $"{id}_{property.Name}", PropertyGridUtils.NicifyName(property.Name), type, value, changed =>
            {
                Undo.RecordObject(script, $"Change {property.Name}");
                script.Set(property.Name, changed);
            });
        }

        if (!asset.Properties.Any(property => script.IsSet(property.Name))) return;
        Origami.Button(paper, $"{id}_reset", "Reset Properties", () =>
        {
            Undo.RecordObject(script, "Reset Properties");
            foreach (LuauProperty property in asset.Properties) script.Reset(property.Name);
        }).Show();
    }
}
