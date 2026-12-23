// Standalone build only (Standalone.props); the workspace build adds its own copy of these lines.
//
// The publicized game assemblies make every member public at compile time. At run time the real assemblies still have
// private/internal members; this attribute tells the runtime to skip access checks for them (CoreCLR honours it by
// full type name, whichever assembly defines the type).
//
// The attribute type is NOT defined here: the public one in MonoMod.Utils (shipped with the game) is used. Defining our
// own copy, even internal, makes LuaCs-compiled C# mods fail with CS0433 (ambiguous type).
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Barotrauma")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("BarotraumaCore")]
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("DedicatedServer")]
