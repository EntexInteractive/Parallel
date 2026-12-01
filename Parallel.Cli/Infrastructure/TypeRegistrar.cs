// Copyright 2026 Entex Interactive

using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console.Cli;

namespace Parallel.Cli.Infrastructure
{
    public sealed class TypeRegistrar(IServiceCollection services) : ITypeRegistrar
    {
        public ITypeResolver Build() => new TypeResolver(services.BuildServiceProvider());

        public void Register(Type service, Type implementation) => services.AddSingleton(service, implementation);

        public void RegisterInstance(Type service, object implementation) => services.AddSingleton(service, implementation);

        public void RegisterLazy(Type service, Func<object> factory) => services.AddSingleton(service, _ => factory());

        private sealed class TypeResolver(ServiceProvider provider) : ITypeResolver, IDisposable
        {
            public object? Resolve(Type? type) => type == null ? null : provider.GetService(type);

            public void Dispose() => provider.Dispose();
        }
    }

    /// <summary>Options shared by commands that work on vaults.</summary>
    public class VaultSettings : CommandSettings
    {
        [CommandOption("--vault <NAME>")]
        [Description("Vault to use (name or number from 'vaults list'). Default: all enabled vaults, or the only one.")]
        public string? Vault { get; init; }

        [CommandOption("--password-file <FILE>")]
        [Description($"Read the vault passphrase from a file. The {VaultAccess.PassphraseVariable} environment variable also works.")]
        public string? PasswordFile { get; init; }
    }
}
