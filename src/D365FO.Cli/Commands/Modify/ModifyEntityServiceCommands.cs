using D365FO.Core.Bridge;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Modify;

/// <summary><c>d365fo modify add-entity-field</c> — add a mapped field to a data entity.</summary>
public sealed class ModifyAddEntityFieldCommand : Command<ModifyAddEntityFieldCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<ENTITY>")]
        [System.ComponentModel.Description("Data entity to add the field to (an extension is used when the entity is not in a custom model).")]
        public string Entity { get; init; } = "";

        [CommandArgument(1, "<FIELD>")]
        [System.ComponentModel.Description("Name of the new entity field.")]
        public string Field { get; init; } = "";

        [CommandOption("--data-source <NAME>")]
        [System.ComponentModel.Description("Entity datasource the field maps to.")]
        public string? DataSource { get; init; }

        [CommandOption("--data-field <FIELD>")]
        [System.ComponentModel.Description("Field of the datasource's table.")]
        public string? DataField { get; init; }

        [CommandOption("--label <LABEL>")]
        public string? Label { get; init; }

        [CommandOption("--mandatory")]
        public bool Mandatory { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.AddEntityField,
            Kind = "dataentityview",
            ObjectName = settings.Entity,
            Member = settings.Field,
            DataSource = settings.DataSource,
            DataField = settings.DataField,
            Label = settings.Label,
            Mandatory = settings.Mandatory,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}

/// <summary><c>d365fo modify service-operation-method</c> — bind a service operation to a method.</summary>
public sealed class ModifyServiceOperationMethodCommand : Command<ModifyServiceOperationMethodCommand.Settings>
{
    public sealed class Settings : ModifyObjectSettings
    {
        [CommandArgument(0, "<SERVICE>")]
        [System.ComponentModel.Description("Service holding the operation.")]
        public string Service { get; init; } = "";

        [CommandArgument(1, "<OPERATION>")]
        [System.ComponentModel.Description("Existing service operation.")]
        public string Operation { get; init; } = "";

        [CommandOption("--method <METHOD>")]
        [System.ComponentModel.Description("Method of the service class the operation calls.")]
        public string? Method { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings) =>
        ModifyRunner.Run(settings, new ObjectModifyEngine.ModifyRequest
        {
            Operation = ObjectModifyEngine.Operation.ServiceOperationMethod,
            Kind = "service",
            ObjectName = settings.Service,
            Member = settings.Operation,
            Value = settings.Method,
            Model = settings.Model,
            ExtensionSuffix = settings.ResolvedExtensionSuffix,
            ExtensionModel = settings.ExtensionModel,
            RequireExtension = settings.RequireExtension,
        });
}