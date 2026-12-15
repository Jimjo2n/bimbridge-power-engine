// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;

namespace Bimbridge.Addin.Revit.Volta
{
    public static class VoltaDispatch
    {
        private static readonly Dictionary<string, Func<VoltaContext, Dictionary<string, object>>> Map = new Dictionary<string, Func<VoltaContext, Dictionary<string, object>>>(StringComparer.OrdinalIgnoreCase)
        {
            ["visual.audit"] = VisualRevit.Audit, ["visual.resolve"] = VisualRevit.Resolve, ["visual.snapshot"] = VisualRevit.SaveSnapshot, ["visual.compare"] = VisualRevit.Compare,
            ["electrical.wire_audit"] = ElectricalRevit.WireAudit, ["electrical.wire_fit"] = ElectricalRevit.WireFit, ["electrical.home_run"] = ElectricalRevit.HomeRun,
            ["electrical.panel_audit"] = ElectricalRevit.PanelAudit, ["electrical.circuit_create"] = ElectricalRevit.CircuitCreate, ["electrical.circuit_reassign"] = ElectricalRevit.CircuitReassign,
            ["electrical.circuit_reconnect"] = ElectricalRevit.CircuitReconnect, ["electrical.panel_reorder"] = ElectricalRevit.PanelReorder, ["electrical.panel_balance"] = ElectricalRevit.PanelBalance,
            ["electrical.load_report"] = ElectricalRevit.LoadReport, ["electrical.switch_assign"] = ElectricalRevit.SwitchAssign, ["electrical.switch_audit"] = ElectricalRevit.SwitchAudit,
            ["sheet.layout"] = DocsRevit.SheetLayout, ["dimension.auto"] = DocsRevit.AutoDimension, ["section.generate"] = DocsRevit.HostSections,
            ["legend.generate"] = DocsRevit.Legend, ["legend.check"] = DocsRevit.LegendCheck,
        };

        public static void Register(string verb, Func<VoltaContext, Dictionary<string, object>> f) => Map[verb] = f;

        public static Dictionary<string, object> Run(VoltaContext c)
        {
            EnsureRegistered();
            if (!Map.TryGetValue(c.Verb, out var f)) throw new ArgumentException(c.Verb + " is not implemented in this add-in");
            var r = f(c);
            if (c.Warnings.Count > 0) r["warnings_volta"] = c.Warnings.Distinct().Take(30).Cast<object>().ToList();
            return r;
        }

        private static bool _registered;
        private static void EnsureRegistered()
        {
            if (_registered) return;
            _registered = true;
            VoltaRegistry.RegisterAll();
        }

        public static IEnumerable<string> Implemented { get { EnsureRegistered(); return Map.Keys; } }
    }

    /// <summary>Second half of the verb table, filled by the other Volta files.</summary>
    public static partial class VoltaRegistry
    {
        public static void RegisterAll() { RegisterFamilies(); RegisterTransfer(); RegisterRuntime(); RegisterStandards(); RegisterGeometry(); RegisterAssistImpl(); }
        static partial void RegisterFamiliesImpl();
        static partial void RegisterTransferImpl();
        static partial void RegisterRuntimeImpl();
        static partial void RegisterStandardsImpl();
        static partial void RegisterGeometryImpl();
        static partial void RegisterAssistImpl();
        private static void RegisterFamilies() => RegisterFamiliesImpl();
        private static void RegisterTransfer() => RegisterTransferImpl();
        private static void RegisterRuntime() => RegisterRuntimeImpl();
        private static void RegisterStandards() => RegisterStandardsImpl();
        private static void RegisterGeometry() => RegisterGeometryImpl();
    }
}
