using Extrode.JauntyQ.Schema;

namespace Extrode.JauntyQ.Cli;

/// <summary>
/// <c>jauntyq schema pull</c>: reflect the live database into the committed
/// snapshot. Free in both tools and implemented once, here.
/// </summary>
public sealed class SchemaPullVerb : IVerb
{
    public string Name => "schema pull";

    public IReadOnlyList<string> Synopsis { get; } = new[]
    {
        $"  {CliHost.CommandName} schema pull   --provider <provider> --connection <connstr> [--output <path>]",
    };

    public IReadOnlyList<string> Help { get; } = new[]
    {
        "  schema pull:    reflect the live database into the snapshot at --output",
        "                  (tables, columns, indexes, foreign keys, procedures, sequences).",
    };

    public async Task<int> RunAsync(string[] args, CliHost host)
    {
        var options = new LiveSchemaOptions();
        for (int i = 0; i < args.Length; i++)
        {
            if (options.TryConsume(args, ref i))
                continue;
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            host.PrintUsage();
            return 1;
        }

        if (!LiveSchema.TryPrepare(options, host, out var extractor, out string dialect, out string connection, out string output))
            return 1;

        try
        {
            var schema = await LiveSchema.ExtractAsync(
                extractor, connection, options.Provider!, dialect, LiveSchema.ProgressStream(verify: false));

            // output is a full path PathSafety confined strictly below the
            // working directory, so it always has a parent; CreateDirectory
            // is a no-op when that parent already exists.
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);

            // Write beside the target and swap it in, so a failed write
            // leaves the committed snapshot as it was rather than truncated.
            // A random suffix: a fixed name would clobber a user's own file of that
            // name and collide between two pulls to the same output.
            string tmp = output + "." + Path.GetRandomFileName() + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tmp, SchemaLoader.Serialize(schema));
                File.Move(tmp, output, overwrite: true);
            }
            catch
            {
                // A failed cleanup must not replace the error that caused it.
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
            Console.WriteLine($"Schema written to {output}");
            return 0;
        }
        catch (Exception ex)
        {
            LiveSchema.ReportFailure("schema pull", ex);
            return 1;
        }
    }
}
