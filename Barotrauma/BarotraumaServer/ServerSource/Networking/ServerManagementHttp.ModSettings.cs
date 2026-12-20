using Barotrauma.Plugins;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Barotrauma
{
    internal sealed partial class ServerManagementHttp
    {
        private sealed record ModGroup(Guid Id, string Name, ModField[] Fields);
        private sealed record ModField(string Name, string Label, string Tooltip, string Kind, object Value,
            bool ReadOnly, object Min = null, object Max = null, int? MaxLength = null);
        private readonly ConditionalWeakTable<SettingsService, EntryId> modIds = new();

        private Guid GetModId(SettingsService service) => modIds.GetValue(service, _ => new EntryId(Guid.NewGuid())).Value;

        private ModGroup[] ReadModSettings() => PluginData.SettingsServices
            .Select(service => new ModGroup(GetModId(service), service.ContentPackage.Name,
                service.RegisteredSettings.Where(setting => setting.ShowInUI).Select(ReadModField).ToArray()))
            .Where(group => group.Fields.Length > 0).OrderBy(group => group.Name).ToArray();

        private static ModField ReadModField(ISetting setting)
        {
            string name = setting.Identifier.Value;
            try
            {
                bool readOnly = !setting.IsAllowedToSet(setting, null);
                return setting switch
                {
                    BooleanSetting b => new(name, b.Label?.Value, b.ToolTip?.Value, "checkbox", b.Value, readOnly),
                    IntSetting i => new(name, i.Label?.Value, i.ToolTip?.Value, "integer", i.Value, readOnly, i.Range.X, i.Range.Y),
                    FloatSetting f when float.IsFinite(f.Value) && float.IsFinite(f.Range.X) && float.IsFinite(f.Range.Y)
                        => new(name, f.Label?.Value, f.ToolTip?.Value, "number", f.Value, readOnly, f.Range.X, f.Range.Y),
                    StringSetting s => new(name, s.Label?.Value, s.ToolTip?.Value, "text", s.Value, readOnly, MaxLength: s.MaxSize),
                    _ => new(name, name, null, "unsupported", null, true)
                };
            }
            catch (Exception)
            {
                // A plugin's permission or localization callback may depend on a client UI.
                return new(name, name, null, "unsupported", null, true);
            }
        }

        private Reply SaveModSettings(Command command)
        {
            if (command.Mod == null) { return null; }
            var service = PluginData.SettingsServices.FirstOrDefault(entry => GetModId(entry) == command.ModId);
            if (service == null) { return Failure(HttpStatusCode.Conflict, "Reload mod settings before editing this mod."); }
            var settings = service.RegisteredSettings.Where(setting => setting.ShowInUI)
                .ToDictionary(setting => setting.Identifier.Value, StringComparer.Ordinal);
            var edits = new List<(Action Apply, Action Undo)>();
            foreach (var (name, value) in command.Mod)
            {
                if (!settings.TryGetValue(name, out var setting) || ReadModField(setting).ReadOnly)
                {
                    return Failure(HttpStatusCode.Forbidden, "This mod setting is unavailable or read-only.");
                }
                switch (setting)
                {
                    case BooleanSetting b when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        Prepare(b, value.GetBoolean());
                        break;
                    case IntSetting i when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int integer)
                        && integer >= i.Range.X && integer <= i.Range.Y:
                        Prepare(i, integer);
                        break;
                    case FloatSetting f when value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out float number)
                        && float.IsFinite(number) && number >= f.Range.X && number <= f.Range.Y:
                        Prepare(f, number);
                        break;
                    case StringSetting s when value.ValueKind == JsonValueKind.String && IsValidText(value.GetString(), s.MaxSize):
                        Prepare(s, value.GetString());
                        break;
                    default:
                        return Failure(HttpStatusCode.BadRequest, $"Invalid value for {name}.");
                }
            }
            if (edits.Count == 0) { return null; }
            try
            {
                foreach (var edit in edits) { edit.Apply(); }
                service.Save();
            }
            catch
            {
                foreach (var edit in edits) { edit.Undo(); }
                throw;
            }
            return null;

            void Prepare<T>(BaseSetting<T> setting, T value) where T : IEquatable<T>
            {
                T original = setting.Value;
                bool dirty = setting.IsDirty;
                edits.Add((() => setting.Set(value), () =>
                {
                    setting.Value = original;
                    setting.IsDirty = dirty;
                }));
            }
        }
    }
}
