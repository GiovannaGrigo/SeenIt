try
{
    if (args.Contains("--activation-postgres")) await AccountActivationChecks.RunAsync(postgres: true);
    else if (args.Contains("--postgres-only")) await PostgresIntegrityChecks.RunAsync();
    else
    {
        await ResendConfirmationSenderChecks.RunAsync();
        await AccountActivationChecks.ConfigurationAsync();
        await AccountActivationChecks.RunAsync();
        await CatalogResilienceChecks.RunAsync();
        await DataIntegrityChecks.RunAsync();
        await RegistrationIntegrationChecks.RunAsync();
        await RateLimitingChecks.RunAsync();
        await RateLimitingRegressionChecks.RunAsync();
    }
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    Environment.ExitCode = 1;
}
