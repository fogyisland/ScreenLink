using System.Reflection;

namespace ScreenLink.Windows.Test;

/// <summary>
/// 列出某个程序集里指定类型的公开成员 —— 用来查第三方库（Vortice）的 API 签名。
///
/// 用法：MfTest.exe api &lt;程序集路径&gt; &lt;类型名&gt;
/// </summary>
internal static class ApiDump
{
    public static int Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length < 1)
        {
            Console.WriteLine("用法：MfTest.exe api <程序集路径> [类型名包含]");
            return 1;
        }

        string dll = args[0];
        string filter = args.Length > 1 ? args[1] : null;

        Assembly asm = Assembly.LoadFrom(dll);
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

        foreach (var t in types.OrderBy(t => t.FullName))
        {
            if (filter != null && !t.FullName!.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;

            var members = t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            var useful = members
                .Where(m => m is MethodInfo mi ? !mi.IsSpecialName : (m is PropertyInfo or FieldInfo or EventInfo))
                .ToList();
            if (useful.Count == 0) continue;

            Console.WriteLine($"  {t.FullName}");
            foreach (var m in useful)
            {
                switch (m)
                {
                    case MethodInfo mi:
                        Console.WriteLine($"      .{mi.Name}({string.Join(", ", mi.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))}) -> {mi.ReturnType.Name}");
                        break;
                    case PropertyInfo pi:
                        Console.WriteLine($"      .{pi.Name} : {pi.PropertyType.Name} {(pi.CanRead ? "get" : "")}{(pi.CanWrite ? "/set" : "")}");
                        break;
                    case FieldInfo fi:
                        Console.WriteLine($"      .{fi.Name} : {fi.FieldType.Name} (field)");
                        break;
                    case EventInfo ei:
                        Console.WriteLine($"      .event {ei.Name} : {ei.EventHandlerType?.Name}");
                        break;
                }
            }
        }
        return 0;
    }
}
