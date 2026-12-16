using Mono.Cecil;
using Mono.Cecil.Cil;

string dll = args[0];
string typeFilter = args[1];
string methodFilter = args.Length > 2 ? args[2] : "";
bool noBody = args.Contains("--list");
var asm = AssemblyDefinition.ReadAssembly(dll);
foreach (var t in asm.MainModule.GetTypes())
{
    if (!t.FullName.Contains(typeFilter, StringComparison.OrdinalIgnoreCase)) continue;
    Console.WriteLine("TYPE " + t.FullName + " : " + t.BaseType?.FullName);
    foreach (var f in t.Fields) Console.WriteLine("  field " + f.FieldType.Name + " " + f.Name);
    foreach (var m in t.Methods)
    {
        if (m.IsConstructor && m.Name != ".ctor") { }
        if (methodFilter.Length > 0 && !m.Name.Contains(methodFilter, StringComparison.OrdinalIgnoreCase)) continue;
        if (m.Name.Contains("k__Backing")) continue;
        Console.WriteLine("  METHOD " + m.Name);
        if (!noBody && m.HasBody) Print(m);
    }
}
static void Print(MethodDefinition m)
{
    foreach (var i in m.Body.Instructions)
        Console.WriteLine("      " + i.Offset.ToString("x4") + ": " + i.OpCode + " " + Fmt(i.Operand));
}
static string Fmt(object? o) => o switch
{
    null => "",
    string s => "\"" + s + "\"",
    Instruction ins => "IL_" + ins.Offset.ToString("x4"),
    MethodReference mr => mr.DeclaringType?.Name + "::" + mr.Name,
    FieldReference fr => fr.DeclaringType?.Name + "::" + fr.Name,
    TypeReference tr => tr.Name,
    VariableDefinition v => "V" + v.Index,
    _ => o.ToString() ?? "",
};
