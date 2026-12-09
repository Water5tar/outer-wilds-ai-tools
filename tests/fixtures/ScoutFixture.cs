using System;

namespace LocalOuterWildsControl
{
    interface IInputAction {}
    interface IInputCommands {}
    interface ICompositeInputCommands : IInputCommands { IInputAction PrimaryAction {get;} }
    interface ISingleInputCommand : IInputCommands { IInputAction Action {get;} }
    class Bind { public string effectivePath; }
    class Input {public Bind[] bindings;}
    class BasicInputAction : IInputAction {public Input Action;}
    class AxisInputAction : IInputAction {public Input Action;}
    class Single : ISingleInputCommand { public IInputAction Action {get;set;} }
    class Composite : ICompositeInputCommands { public IInputAction PrimaryAction {get;set;} }
    class ScoutFixture
    {
        public static void Main()
        {
            var binding = new Input { bindings = new[]{new Bind{effectivePath="<Gamepad>/a"},
                new Bind{effectivePath="<Mouse>/rightButton"}} };
            var axis = new AxisInputAction{Action=binding};
            var basic = new BasicInputAction{Action=binding};
            foreach (var cmd in new IInputCommands[]{new Single{Action=axis},new Single{Action=basic},
                new Composite{PrimaryAction=axis},new Composite{PrimaryAction=basic}})
                if (ScoutBindings.Binding(cmd)!="<Mouse>/rightButton") throw new Exception("mouse binding");
            binding.bindings = new[]{new Bind{effectivePath="<Keyboard>/4"}};
            if (ScoutBindings.Binding(new Single{Action=axis})!="<Keyboard>/4") throw new Exception("key binding");
            if (ScoutBindings.Binding(null)!=null) throw new Exception("missing input");
        }
    }
}
