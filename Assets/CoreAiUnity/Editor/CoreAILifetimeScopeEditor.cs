using CoreAI.Composition;
using UnityEditor;
using UnityEngine;

namespace CoreAI.Editor
{
    /// <summary>Inspector for the root CoreAI scope and its optional child modules.</summary>
    [CustomEditor(inspectedType: typeof(CoreAILifetimeScope))]
    public sealed class CoreAILifetimeScopeEditor : UnityEditor.Editor
    {
        /// <inheritdoc />
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            DrawPropertiesExcluding(
                obj: serializedObject,
                "m_Script",
                "worldPrefabRegistry",
                "legacyLuaAllowedScenes",
                "legacyEnableFullLuaAccess",
                "legacyEnableFullLuaPrivateAccess");
            serializedObject.ApplyModifiedProperties();

            CoreAILifetimeScope scope = (CoreAILifetimeScope)target;
            CoreAiLuaWorldModule module = scope.LuaWorldModule;
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(label: "Lua / World Commands", style: EditorStyles.boldLabel);

            if (module == null)
            {
                EditorGUILayout.HelpBox(
                    message:
                    "Optional. Add a child module to configure world-command spawn prefabs and scene access. " +
                    "Existing serialized settings are copied during migration. The Lua capability tier " +
                    "(Full access) is set on CoreAiModsLifetimeScope.",
                    type: MessageType.Info);
                if (GUILayout.Button(text: "Add Lua / World Commands Module")) CreateModule(scope: scope);

                return;
            }

            using (new EditorGUI.DisabledScope(disabled: true))
            {
                EditorGUILayout.ObjectField(label: "Active module", obj: module, objType: typeof(CoreAiLuaWorldModule),
                    allowSceneObjects: true);
            }

            if (GUILayout.Button(text: "Select Lua / World Commands Module"))
                Selection.activeObject = module.gameObject;
        }

        private static void CreateModule(CoreAILifetimeScope scope)
        {
            GameObject child = new(name: "Lua and World Commands");
            Undo.RegisterCreatedObjectUndo(objectToUndo: child, name: "Add CoreAI Lua module");
            child.transform.SetParent(parent: scope.transform, worldPositionStays: false);
            CoreAiLuaWorldModule module = Undo.AddComponent<CoreAiLuaWorldModule>(gameObject: child);
            scope.CopyLegacyLuaWorldConfigurationTo(module: module);
            Undo.RecordObject(objectToUndo: scope, name: "Assign CoreAI Lua module");
            scope.SetLuaWorldModuleForMigration(module: module);
            EditorUtility.SetDirty(target: scope);
            EditorUtility.SetDirty(target: module);
            Selection.activeObject = child;
        }
    }
}
