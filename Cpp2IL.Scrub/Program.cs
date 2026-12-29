using Cpp2IL.Scrub;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
return ScrubCommandLine.Run(args, Console.Out, Console.Error, cancellation.Token);
