using Auth.Api.Infrastructure;

// `Auth.Api migrate` applies the database migrations, seeds the admin user and exits.
if (args.Length > 0 && args[0] == "migrate")
{
    return await MigrateCommand.RunAsync(Environment.GetEnvironmentVariable, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok());

app.Run();
return 0;
