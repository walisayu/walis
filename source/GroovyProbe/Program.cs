using Walis.Core.Jenkins;

// Finding: Walis.Core/GroovyParser/unbounded-recursion-depth
// Parses "x = " followed by N '(' on a thread with an explicit stack size.
// If the recursive-descent parser has no depth guard, deep input exhausts the
// stack; a .NET stack overflow cannot be caught and terminates this process.
// Usage: GroovyProbe <nestingDepth> <stackKiB>
var depth = args.Length > 0 ? int.Parse(args[0]) : 1000;
var stackKib = args.Length > 1 ? int.Parse(args[1]) : 1536; // ~ default secondary-thread stack

var content = "x = " + new string('(', depth);
var thread = new Thread(() =>
{
    try
    {
        _ = JenkinsImporter.Import(content, null);
        Console.WriteLine("RETURNED_WITHOUT_LIMIT");
        Environment.ExitCode = 2;
    }
    catch (GroovyParseLimitException)
    {
        Console.WriteLine("LIMIT_REJECTED");
    }
}, stackKib * 1024);
thread.Start();
thread.Join();
Console.WriteLine("JOINED-OK");
