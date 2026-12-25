using DataTrace.Application.Configuration;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

public class ConfigurationSimulationServiceTests
{
    private readonly ConfigurationSimulationService _sut = new();

    [Fact]
    public void Empty_recipe_code_uses_tag_limits_instead_of_last_recipe_override()
    {
        var snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 1,
                    Code = "ST010",
                    Enabled = true,
                    Sequence = 1,
                    Tags =
                    [
                        new TagDefinition
                        {
                            Id = 11,
                            StationId = 1,
                            Name = "压力",
                            Source = TagDataSource.Plc,
                            Address = "D100",
                            LowerLimit = 10,
                            UpperLimit = 20,
                            Enabled = true
                        }
                    ]
                }
            ],
            Recipes =
            [
                new Recipe
                {
                    Id = 1,
                    Code = "R1",
                    Limits =
                    [
                        new RecipeLimit { RecipeId = 1, TagId = 11, LowerLimit = 50, UpperLimit = 60 }
                    ]
                }
            ]
        };

        var result = _sut.Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            RecipeCode = null,
            PointRawValues = new Dictionary<string, double?> { ["ST010/压力"] = 15.0 }
        });

        Assert.True(result.Success);
        Assert.Equal(Judgement.Ok, result.Judgement);
        Assert.Equal(ResultCodes.Success, result.ResponseCode);
    }

    [Fact]
    public void Unsaved_draft_tags_with_zero_id_do_not_collide_in_limit_lookup()
    {
        var snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 1,
                    Code = "ST010",
                    Enabled = true,
                    Sequence = 1,
                    Tags =
                    [
                        new TagDefinition { Id = 0, Name = "压力", Source = TagDataSource.Plc, Address = "D100", LowerLimit = 1, UpperLimit = 5, Enabled = true }
                    ]
                },
                new Station
                {
                    Id = 2,
                    Code = "ST020",
                    Enabled = true,
                    Sequence = 2,
                    Tags =
                    [
                        new TagDefinition { Id = 0, Name = "温度", Source = TagDataSource.Plc, Address = "D200", LowerLimit = 50, UpperLimit = 80, Enabled = true }
                    ]
                }
            ],
            Recipes =
            [
                new Recipe
                {
                    Id = 1,
                    Code = "R1",
                    Limits = [new RecipeLimit { RecipeId = 1, TagId = 0, LowerLimit = 100, UpperLimit = 200 }]
                }
            ]
        };

        var result = _sut.Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            RecipeCode = "R1",
            PointRawValues = new Dictionary<string, double?>
            {
                ["ST010/压力"] = 3.0,
                ["ST020/温度"] = 60.0
            }
        });

        Assert.True(result.Success);
        Assert.Equal(Judgement.Ok, result.Judgement);
    }

    [Fact]
    public void Evaluates_json_file_and_computed_tags()
    {
        var snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 1,
                    Code = "ST010",
                    Enabled = true,
                    Sequence = 1,
                    Tags =
                    [
                        new TagDefinition { Id = 1, Name = "A", Source = TagDataSource.Plc, Address = "D100", Enabled = true },
                        new TagDefinition { Id = 2, Name = "B", Source = TagDataSource.JsonFile, Address = "b_val", Enabled = true },
                        new TagDefinition { Id = 3, Name = "总和", Source = TagDataSource.Computed, Expression = "A + B", LowerLimit = 10, UpperLimit = 30, Enabled = true }
                    ]
                }
            ]
        };

        var result = _sut.Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            PointRawValues = new Dictionary<string, double?>
            {
                ["ST010/A"] = 12.0,
                ["ST010/B"] = 8.0
            }
        });

        Assert.True(result.Success);
        Assert.Equal(Judgement.Ok, result.Judgement);
        Assert.Contains(result.Steps, s => s.Name == "DataDecode" && s.Subject == "ST010/总和" && s.Message.Contains("20"));
    }
}
