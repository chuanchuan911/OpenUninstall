using System.Text;
using OpenUninstall.Cli;

Console.OutputEncoding = Encoding.UTF8;
return await new CliApplication(Console.Out, Console.Error).RunAsync(args);
