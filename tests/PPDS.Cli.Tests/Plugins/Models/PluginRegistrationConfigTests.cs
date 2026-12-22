using System.Text.Json;
using System.Text.Json.Serialization;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Plugins.Models;
using Xunit;

namespace PPDS.Cli.Tests.Plugins.Models;

public class PluginRegistrationConfigTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    [Theory]
    [InlineData("plugins")]
    [InlineData("PLuGins")]
    public void Validate_ToolsPluginListWithoutTypes_ReportsMigration(string key)
    {
        var config = JsonSerializer.Deserialize<PluginRegistrationConfig>($$"""
            {"assemblies":[{"name":"Orders","{{key}}":[]}]}
            """, JsonOptions)!;
        var error = Assert.Throws<PpdsException>(config.Validate);
        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Contains("Orders", error.Message);
        Assert.Contains("PPDS.Tools 1.x", error.Message);
        Assert.Contains("ppds plugins extract", error.Message);
        Assert.Contains("--overwrite", error.Message);
    }

    [Theory]
    [InlineData("""{"name":"Orders","types":[]}""")]
    [InlineData("""{"name":"Orders","plugins":[],"types":[{"typeName":"Orders.Update"}]}""")]
    public void Validate_IntentionalEmptyOrPopulatedTypes_AcceptsAssembly(string assembly)
    {
        JsonSerializer.Deserialize<PluginRegistrationConfig>(
            $$"""{"assemblies":[{{assembly}}]}""", JsonOptions)!.Validate();
    }

    #region Serialization Tests

    [Fact]
    public void Serialize_EmptyConfig_ProducesValidJson()
    {
        var config = new PluginRegistrationConfig();
        var json = JsonSerializer.Serialize(config, JsonOptions);

        Assert.Contains("\"version\"", json);
        Assert.Contains("\"assemblies\"", json);
    }

    [Fact]
    public void Serialize_ConfigWithSchema_IncludesSchemaProperty()
    {
        var config = new PluginRegistrationConfig
        {
            Schema = "https://example.com/schema.json"
        };
        var json = JsonSerializer.Serialize(config, JsonOptions);

        Assert.Contains("\"$schema\"", json);
        Assert.Contains("https://example.com/schema.json", json);
    }

    [Fact]
    public void Serialize_ConfigWithGeneratedAt_IncludesTimestamp()
    {
        var timestamp = DateTimeOffset.UtcNow;
        var config = new PluginRegistrationConfig
        {
            GeneratedAt = timestamp
        };
        var json = JsonSerializer.Serialize(config, JsonOptions);

        Assert.Contains("\"generatedAt\"", json);
    }

    [Fact]
    public void Serialize_FullConfig_ProducesCorrectStructure()
    {
        var config = new PluginRegistrationConfig
        {
            Version = "1.0",
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "MyPlugins",
                    Type = "Assembly",
                    Path = "bin/MyPlugins.dll",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.AccountPlugin",
                            Steps =
                            [
                                new PluginStepConfig
                                {
                                    Name = "AccountPlugin: Update of account",
                                    Message = "Update",
                                    Entity = "account",
                                    Stage = "PostOperation",
                                    Mode = "Asynchronous",
                                    Images =
                                    [
                                        new PluginImageConfig
                                        {
                                            Name = "PreImage",
                                            ImageType = "PreImage",
                                            Attributes = "name,telephone1"
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        var json = JsonSerializer.Serialize(config, JsonOptions);

        Assert.Contains("\"name\": \"MyPlugins\"", json);
        Assert.Contains("\"typeName\": \"MyPlugins.AccountPlugin\"", json);
        Assert.Contains("\"message\": \"Update\"", json);
        Assert.Contains("\"entity\": \"account\"", json);
        Assert.Contains("\"stage\": \"PostOperation\"", json);
        Assert.Contains("\"mode\": \"Asynchronous\"", json);
        Assert.Contains("\"imageType\": \"PreImage\"", json);
    }

    #endregion

    #region Deserialization Tests

    [Fact]
    public void Deserialize_MinimalJson_Succeeds()
    {
        var json = """
        {
            "version": "1.0",
            "assemblies": []
        }
        """;

        var config = JsonSerializer.Deserialize<PluginRegistrationConfig>(json, JsonOptions);

        Assert.NotNull(config);
        Assert.Equal("1.0", config.Version);
        Assert.Empty(config.Assemblies);
    }

    [Fact]
    public void Deserialize_FullJson_Succeeds()
    {
        var json = """
        {
            "$schema": "https://example.com/schema.json",
            "version": "1.0",
            "generatedAt": "2024-01-15T10:30:00Z",
            "assemblies": [
                {
                    "name": "MyPlugins",
                    "type": "Assembly",
                    "path": "bin/MyPlugins.dll",
                    "allTypeNames": ["MyPlugins.AccountPlugin"],
                    "types": [
                        {
                            "typeName": "MyPlugins.AccountPlugin",
                            "steps": [
                                {
                                    "name": "AccountPlugin: Update of account",
                                    "message": "Update",
                                    "entity": "account",
                                    "stage": "PostOperation",
                                    "mode": "Asynchronous",
                                    "executionOrder": 1,
                                    "filteringAttributes": "name,telephone1",
                                    "images": [
                                        {
                                            "name": "PreImage",
                                            "imageType": "PreImage",
                                            "attributes": "name,telephone1"
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                }
            ]
        }
        """;

        var config = JsonSerializer.Deserialize<PluginRegistrationConfig>(json, JsonOptions);

        Assert.NotNull(config);
        Assert.Equal("1.0", config.Version);
        Assert.Single(config.Assemblies);

        var assembly = config.Assemblies[0];
        Assert.Equal("MyPlugins", assembly.Name);
        Assert.Equal("Assembly", assembly.Type);
        Assert.Single(assembly.Types);

        var type = assembly.Types[0];
        Assert.Equal("MyPlugins.AccountPlugin", type.TypeName);
        Assert.Single(type.Steps);

        var step = type.Steps[0];
        Assert.Equal("Update", step.Message);
        Assert.Equal("account", step.Entity);
        Assert.Equal("PostOperation", step.Stage);
        Assert.Equal("Asynchronous", step.Mode);
        Assert.Single(step.Images);

        var image = step.Images[0];
        Assert.Equal("PreImage", image.Name);
        Assert.Equal("PreImage", image.ImageType);
    }

    [Fact]
    public void Deserialize_NugetPackage_Succeeds()
    {
        var json = """
        {
            "version": "1.0",
            "assemblies": [
                {
                    "name": "MyPlugins",
                    "type": "Nuget",
                    "packagePath": "bin/MyPlugins.1.0.0.nupkg",
                    "solution": "my_solution",
                    "types": []
                }
            ]
        }
        """;

        var config = JsonSerializer.Deserialize<PluginRegistrationConfig>(json, JsonOptions);

        Assert.NotNull(config);
        var assembly = config.Assemblies[0];
        Assert.Equal("Nuget", assembly.Type);
        Assert.Equal("bin/MyPlugins.1.0.0.nupkg", assembly.PackagePath);
        Assert.Equal("my_solution", assembly.Solution);
    }

    #endregion

    #region Round-Trip Tests

    [Fact]
    public void RoundTrip_PreservesAllProperties()
    {
        var original = new PluginRegistrationConfig
        {
            Schema = "https://example.com/schema.json",
            Version = "1.0",
            GeneratedAt = DateTimeOffset.Parse("2024-01-15T10:30:00Z"),
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Type = "Assembly",
                    Path = "bin/TestPlugins.dll",
                    Solution = "test_solution",
                    AllTypeNames = ["TestPlugins.Plugin1", "TestPlugins.Plugin2"],
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "TestPlugins.Plugin1",
                            Steps =
                            [
                                new PluginStepConfig
                                {
                                    Name = "Plugin1: Create of contact",
                                    Message = "Create",
                                    Entity = "contact",
                                    SecondaryEntity = null,
                                    Stage = "PreOperation",
                                    Mode = "Synchronous",
                                    ExecutionOrder = 10,
                                    FilteringAttributes = null,
                                    UnsecureConfiguration = "some config",
                                    StepId = "step1",
                                    Images = []
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<PluginRegistrationConfig>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.Schema, deserialized.Schema);
        Assert.Equal(original.Version, deserialized.Version);
        Assert.Equal(original.Assemblies.Count, deserialized.Assemblies.Count);

        var origAssembly = original.Assemblies[0];
        var deserAssembly = deserialized.Assemblies[0];
        Assert.Equal(origAssembly.Name, deserAssembly.Name);
        Assert.Equal(origAssembly.Type, deserAssembly.Type);
        Assert.Equal(origAssembly.Solution, deserAssembly.Solution);
        Assert.Equal(origAssembly.AllTypeNames.Count, deserAssembly.AllTypeNames.Count);

        var origStep = origAssembly.Types[0].Steps[0];
        var deserStep = deserAssembly.Types[0].Steps[0];
        Assert.Equal(origStep.Name, deserStep.Name);
        Assert.Equal(origStep.Message, deserStep.Message);
        Assert.Equal(origStep.ExecutionOrder, deserStep.ExecutionOrder);
        Assert.Equal(origStep.UnsecureConfiguration, deserStep.UnsecureConfiguration);
        Assert.Equal(origStep.StepId, deserStep.StepId);
    }

    #endregion

    #region CustomApi Serialization Tests

    [Fact]
    public void Serialize_ConfigWithCustomApis_IncludesCustomApisSection()
    {
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "MyPlugins",
                    CustomApis =
                    [
                        new CustomApiConfig
                        {
                            UniqueName = "ppds_TestApi",
                            DisplayName = "Test Api",
                            PluginTypeName = "MyPlugins.TestApiPlugin"
                        }
                    ]
                }
            ]
        };

        var json = JsonSerializer.Serialize(config, JsonOptions);

        Assert.Contains("\"customApis\"", json);
        Assert.Contains("\"ppds_TestApi\"", json);
        Assert.Contains("\"Test Api\"", json);
        Assert.Contains("\"MyPlugins.TestApiPlugin\"", json);
    }

    [Fact]
    public void Serialize_CustomApiConfig_OmitsNullOptionalProperties()
    {
        var api = new CustomApiConfig
        {
            UniqueName = "ppds_TestApi",
            DisplayName = "Test Api",
            PluginTypeName = "MyPlugins.TestApiPlugin"
            // Name, Description, BindingType, etc. left null
        };

        var json = JsonSerializer.Serialize(api, JsonOptions);

        Assert.DoesNotContain("\"name\"", json);
        Assert.DoesNotContain("\"description\"", json);
        Assert.DoesNotContain("\"bindingType\"", json);
        Assert.DoesNotContain("\"boundEntity\"", json);
        Assert.DoesNotContain("\"executePrivilegeName\"", json);
        Assert.DoesNotContain("\"allowedProcessingStepType\"", json);
        Assert.DoesNotContain("\"parameters\"", json);
    }

    [Fact]
    public void Serialize_CustomApiConfig_OmitsDefaultBoolProperties()
    {
        var api = new CustomApiConfig
        {
            UniqueName = "ppds_TestApi",
            DisplayName = "Test Api",
            PluginTypeName = "MyPlugins.TestApiPlugin",
            IsFunction = false,
            IsPrivate = false
        };

        var json = JsonSerializer.Serialize(api, JsonOptions);

        // WhenWritingDefault means false bools are omitted
        Assert.DoesNotContain("\"isFunction\"", json);
        Assert.DoesNotContain("\"isPrivate\"", json);
    }

    [Fact]
    public void Serialize_CustomApiConfig_IncludesNonDefaultBoolProperties()
    {
        var api = new CustomApiConfig
        {
            UniqueName = "ppds_TestApi",
            DisplayName = "Test Api",
            PluginTypeName = "MyPlugins.TestApiPlugin",
            IsFunction = true,
            IsPrivate = true
        };

        var json = JsonSerializer.Serialize(api, JsonOptions);

        Assert.Contains("\"isFunction\": true", json);
        Assert.Contains("\"isPrivate\": true", json);
    }

    [Fact]
    public void Serialize_CustomApiConfig_WithParameters_IncludesParametersSection()
    {
        var api = new CustomApiConfig
        {
            UniqueName = "ppds_TestApi",
            DisplayName = "Test Api",
            PluginTypeName = "MyPlugins.TestApiPlugin",
            Parameters =
            [
                new CustomApiParameterConfig
                {
                    Name = "OrderId",
                    Type = "Guid",
                    Direction = "Input"
                },
                new CustomApiParameterConfig
                {
                    Name = "Result",
                    Type = "String",
                    Direction = "Output"
                }
            ]
        };

        var json = JsonSerializer.Serialize(api, JsonOptions);

        Assert.Contains("\"parameters\"", json);
        Assert.Contains("\"OrderId\"", json);
        Assert.Contains("\"Guid\"", json);
        Assert.Contains("\"Input\"", json);
        Assert.Contains("\"Result\"", json);
        Assert.Contains("\"Output\"", json);
    }

    [Fact]
    public void Deserialize_ConfigWithCustomApis_RestoresCustomApis()
    {
        var json = """
        {
            "version": "1.0",
            "assemblies": [
                {
                    "name": "MyPlugins",
                    "types": [],
                    "customApis": [
                        {
                            "uniqueName": "ppds_TestApi",
                            "displayName": "Test Api",
                            "pluginTypeName": "MyPlugins.TestApiPlugin",
                            "bindingType": "Entity",
                            "boundEntity": "account",
                            "isFunction": true,
                            "parameters": [
                                {
                                    "name": "OrderId",
                                    "type": "Guid",
                                    "direction": "Input"
                                }
                            ]
                        }
                    ]
                }
            ]
        }
        """;

        var config = JsonSerializer.Deserialize<PluginRegistrationConfig>(json, JsonOptions);

        Assert.NotNull(config);
        var assembly = config.Assemblies[0];
        Assert.NotNull(assembly.CustomApis);
        Assert.Single(assembly.CustomApis);

        var api = assembly.CustomApis[0];
        Assert.Equal("ppds_TestApi", api.UniqueName);
        Assert.Equal("Test Api", api.DisplayName);
        Assert.Equal("MyPlugins.TestApiPlugin", api.PluginTypeName);
        Assert.Equal("Entity", api.BindingType);
        Assert.Equal("account", api.BoundEntity);
        Assert.True(api.IsFunction);
        Assert.NotNull(api.Parameters);
        Assert.Single(api.Parameters);
        Assert.Equal("OrderId", api.Parameters[0].Name);
        Assert.Equal("Guid", api.Parameters[0].Type);
        Assert.Equal("Input", api.Parameters[0].Direction);
    }

    [Fact]
    public void Deserialize_ConfigWithoutCustomApis_CustomApisIsNull()
    {
        var json = """
        {
            "version": "1.0",
            "assemblies": [
                {
                    "name": "MyPlugins",
                    "types": []
                }
            ]
        }
        """;

        var config = JsonSerializer.Deserialize<PluginRegistrationConfig>(json, JsonOptions);

        Assert.NotNull(config);
        Assert.Null(config.Assemblies[0].CustomApis);
    }

    [Fact]
    public void RoundTrip_CustomApiConfig_PreservesAllProperties()
    {
        var original = new CustomApiConfig
        {
            UniqueName = "ppds_ProcessOrder",
            DisplayName = "Process Order",
            Name = "process_order",
            Description = "Processes an order",
            PluginTypeName = "MyPlugins.ProcessOrderPlugin",
            BindingType = "Entity",
            BoundEntity = "salesorder",
            IsFunction = true,
            IsPrivate = false,
            ExecutePrivilegeName = "prvProcessOrder",
            AllowedProcessingStepType = "AsyncOnly",
            Parameters =
            [
                new CustomApiParameterConfig
                {
                    Name = "OrderId",
                    UniqueName = "ppds_OrderId",
                    DisplayName = "Order ID",
                    Description = "The order to process",
                    Type = "Guid",
                    IsOptional = false,
                    Direction = "Input"
                },
                new CustomApiParameterConfig
                {
                    Name = "ConfirmationNumber",
                    Type = "String",
                    IsOptional = false,
                    Direction = "Output"
                }
            ]
        };

        var json = JsonSerializer.Serialize(original, JsonOptions);
        var deserialized = JsonSerializer.Deserialize<CustomApiConfig>(json, JsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.UniqueName, deserialized.UniqueName);
        Assert.Equal(original.DisplayName, deserialized.DisplayName);
        Assert.Equal(original.Name, deserialized.Name);
        Assert.Equal(original.Description, deserialized.Description);
        Assert.Equal(original.PluginTypeName, deserialized.PluginTypeName);
        Assert.Equal(original.BindingType, deserialized.BindingType);
        Assert.Equal(original.BoundEntity, deserialized.BoundEntity);
        Assert.Equal(original.IsFunction, deserialized.IsFunction);
        Assert.Equal(original.ExecutePrivilegeName, deserialized.ExecutePrivilegeName);
        Assert.Equal(original.AllowedProcessingStepType, deserialized.AllowedProcessingStepType);
        Assert.NotNull(deserialized.Parameters);
        Assert.Equal(2, deserialized.Parameters.Count);

        var origParam = original.Parameters[0];
        var deserParam = deserialized.Parameters[0];
        Assert.Equal(origParam.Name, deserParam.Name);
        Assert.Equal(origParam.UniqueName, deserParam.UniqueName);
        Assert.Equal(origParam.DisplayName, deserParam.DisplayName);
        Assert.Equal(origParam.Description, deserParam.Description);
        Assert.Equal(origParam.Type, deserParam.Type);
        Assert.Equal(origParam.Direction, deserParam.Direction);
    }

    #endregion

    #region Validation Tests

    [Fact]
    public void Validate_ValidExecutionOrder_DoesNotThrow()
    {
        var config = CreateConfigWithExecutionOrder(1);
        config.Validate(); // Should not throw
    }

    [Fact]
    public void Validate_MaxExecutionOrder_DoesNotThrow()
    {
        var config = CreateConfigWithExecutionOrder(999999);
        config.Validate(); // Should not throw
    }

    [Fact]
    public void Validate_ExecutionOrderBelowMinimum_Throws()
    {
        var config = CreateConfigWithExecutionOrder(0);

        var ex = Assert.Throws<InvalidOperationException>(() => config.Validate());
        Assert.Contains("invalid executionOrder", ex.Message);
        Assert.Contains("0", ex.Message);
    }

    [Fact]
    public void Validate_ExecutionOrderAboveMaximum_Throws()
    {
        var config = CreateConfigWithExecutionOrder(1000000);

        var ex = Assert.Throws<InvalidOperationException>(() => config.Validate());
        Assert.Contains("invalid executionOrder", ex.Message);
        Assert.Contains("1000000", ex.Message);
    }

    [Fact]
    public void Validate_MultipleInvalidSteps_ReportsAll()
    {
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "Plugin1",
                            Steps =
                            [
                                new PluginStepConfig { Name = "Step1", ExecutionOrder = 0 },
                                new PluginStepConfig { Name = "Step2", ExecutionOrder = 1000000 }
                            ]
                        }
                    ]
                }
            ]
        };

        var ex = Assert.Throws<InvalidOperationException>(() => config.Validate());
        Assert.Contains("Step1", ex.Message);
        Assert.Contains("Step2", ex.Message);
    }

    [Fact]
    public void Validate_EmptyConfig_DoesNotThrow()
    {
        var config = new PluginRegistrationConfig();
        config.Validate(); // Should not throw
    }

    [Fact]
    public void Validate_DuplicateExplicitStepNames_ThrowsWithActionableMessage()
    {
        // Both steps have the same explicit Name on the same plugin type.
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.AccountPlugin",
                            Steps =
                            [
                                new PluginStepConfig { Name = "DupName", Message = "Create", Entity = "account" },
                                new PluginStepConfig { Name = "DupName", Message = "Update", Entity = "account" }
                            ]
                        }
                    ]
                }
            ]
        };

        var ex = Assert.Throws<PpdsException>(() => config.Validate());
        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains("DupName", ex.UserMessage);
        Assert.Contains("MyPlugins.AccountPlugin", ex.UserMessage);
        Assert.Contains("explicit name", ex.UserMessage);
        // Actionable remediation guidance
        Assert.Contains("unique explicit Name", ex.UserMessage);
    }

    [Fact]
    public void Validate_DuplicateAutoGeneratedStepNames_ThrowsWithActionableMessage()
    {
        // Both steps auto-generate to "MyPlugins.AccountPlugin: Create of account".
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.AccountPlugin",
                            Steps =
                            [
                                new PluginStepConfig { Message = "Create", Entity = "account" },
                                new PluginStepConfig { Message = "Create", Entity = "account" }
                            ]
                        }
                    ]
                }
            ]
        };

        var ex = Assert.Throws<PpdsException>(() => config.Validate());
        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains("MyPlugins.AccountPlugin: Create of account", ex.UserMessage);
        Assert.Contains("auto-generated", ex.UserMessage);
    }

    [Fact]
    public void Validate_ExplicitAndAutoGeneratedCollision_Throws()
    {
        // One step has explicit Name that matches the auto-generated name of another step.
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.AccountPlugin",
                            Steps =
                            [
                                new PluginStepConfig
                                {
                                    Name = "MyPlugins.AccountPlugin: Create of account",
                                    Message = "Create",
                                    Entity = "account"
                                },
                                new PluginStepConfig { Message = "Create", Entity = "account" }
                            ]
                        }
                    ]
                }
            ]
        };

        var ex = Assert.Throws<PpdsException>(() => config.Validate());
        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains("MyPlugins.AccountPlugin: Create of account", ex.UserMessage);
    }

    [Fact]
    public void Validate_SameNameOnDifferentPluginTypes_DoesNotThrow()
    {
        // Scope of uniqueness is per plugin type — the same name on two different types is fine.
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.Plugin1",
                            Steps = [new PluginStepConfig { Name = "Shared", Message = "Create", Entity = "account" }]
                        },
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.Plugin2",
                            Steps = [new PluginStepConfig { Name = "Shared", Message = "Create", Entity = "account" }]
                        }
                    ]
                }
            ]
        };

        config.Validate(); // Should not throw
    }

    [Fact]
    public void Validate_SameAutoGeneratedNameShapeOnDifferentPluginTypes_DoesNotThrow()
    {
        // Auto-generated names include the type name, and uniqueness is per plugin type, so
        // identical Message/Entity pairs on two types are valid.
        var config = new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.Plugin1",
                            Steps = [new PluginStepConfig { Message = "Create", Entity = "account" }]
                        },
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.Plugin2",
                            Steps = [new PluginStepConfig { Message = "Create", Entity = "account" }]
                        }
                    ]
                }
            ]
        };

        config.Validate(); // Should not throw
    }

    [Fact]
    public void Validate_DuplicateStepNames_MapToValidationCodeAndInvalidArgumentsExit()
    {
        // GH #1668: a duplicate step name is invalid configuration, not an internal error.
        var config = CreateConfigWithDuplicateAutoGeneratedSteps();

        var ex = Assert.Throws<PpdsException>(() => config.Validate());

        var error = ExceptionMapper.Map(ex, context: "deploying plugins");
        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.Code);
        Assert.NotEqual(ErrorCodes.Operation.Internal, error.Code);
        Assert.StartsWith("Plugin registration configuration is invalid:", error.Message);
        Assert.Contains("MyPlugins.AccountPlugin: Create of account", error.Message);
        Assert.Equal(ExitCodes.InvalidArguments, ExceptionMapper.ToExitCode(ex));
        Assert.Equal(3, ExceptionMapper.ToExitCode(ex));
    }

    [Fact]
    public void Validate_DuplicateStepNamesWithInvalidExecutionOrder_ReportsBothWithValidationCode()
    {
        var config = CreateConfigWithDuplicateAutoGeneratedSteps();
        config.Assemblies[0].Types[0].Steps[0].ExecutionOrder = 0;

        var ex = Assert.Throws<PpdsException>(() => config.Validate());
        Assert.Equal(ErrorCodes.Validation.InvalidValue, ex.ErrorCode);
        Assert.Contains("invalid executionOrder", ex.UserMessage);
        Assert.Contains("steps resolving to the same name", ex.UserMessage);
    }

    [Fact]
    public void Validate_ExecutionOrderOnly_KeepsInvalidOperationException()
    {
        // #1668 reclassifies only duplicate step names; other diagnostics keep their type.
        var config = CreateConfigWithExecutionOrder(0);

        // Assert.Throws matches the exact type, so this also proves it is not a PpdsException.
        var ex = Assert.Throws<InvalidOperationException>(() => config.Validate());
        Assert.Contains("invalid executionOrder", ex.Message);
    }

    private static PluginRegistrationConfig CreateConfigWithDuplicateAutoGeneratedSteps()
    {
        return new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "MyPlugins.AccountPlugin",
                            Steps =
                            [
                                new PluginStepConfig { Message = "Create", Entity = "account" },
                                new PluginStepConfig { Message = "Create", Entity = "account" }
                            ]
                        }
                    ]
                }
            ]
        };
    }

    private static PluginRegistrationConfig CreateConfigWithExecutionOrder(int executionOrder)
    {
        return new PluginRegistrationConfig
        {
            Assemblies =
            [
                new PluginAssemblyConfig
                {
                    Name = "TestPlugins",
                    Types =
                    [
                        new PluginTypeConfig
                        {
                            TypeName = "TestPlugin",
                            Steps =
                            [
                                new PluginStepConfig
                                {
                                    Name = "TestStep",
                                    Message = "Create",
                                    Entity = "account",
                                    ExecutionOrder = executionOrder
                                }
                            ]
                        }
                    ]
                }
            ]
        };
    }

    #endregion
}
