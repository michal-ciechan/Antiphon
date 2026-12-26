using Antiphon.Ci;

if (args.Length != 3)
{
    Console.Error.WriteLine("usage: windows-suite-filter <suite> <platform> <profile>");
    return 2;
}

var path = Path.Combine("tests", "test-execution-policy.json");
if (!File.Exists(path))
{
    Console.Error.WriteLine("missing " + path);
    return 2;
}

try
{
    Console.WriteLine(WindowsSuiteFilter.TreeNode(File.ReadAllText(path), args[0], args[1], args[2]));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
