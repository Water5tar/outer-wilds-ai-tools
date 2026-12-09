using System;

namespace LocalOuterWildsControl
{
    internal static class ScoutBindings
    {
        internal static string Binding(IInputCommands command)
        {
            var single = command as ISingleInputCommand;
            var composite = command as ICompositeInputCommands;
            IInputAction wrapped = single != null ? single.Action :
                (composite == null ? null : composite.PrimaryAction);
            var basic = wrapped as BasicInputAction;
            var axis = wrapped as AxisInputAction;
            var action = basic != null ? basic.Action : (axis != null ? axis.Action : null);
            if (action == null) return null;
            foreach (var binding in action.bindings)
            {
                string path = binding.effectivePath;
                if (String.IsNullOrEmpty(path)) continue;
                if (path.StartsWith("<Mouse>/", StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith("<Keyboard>/", StringComparison.OrdinalIgnoreCase)) return path;
            }
            return null;
        }
    }
}
