using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.AgentKit.Messages;
using Aiursoft.DocsViewer.AgentExam;
using Aiursoft.DocsViewer.Services.Agents;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public sealed class AgentExamTests
{
    private static string Scenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "docs-baseline-v1.json");

    [TestMethod]
    public async Task OfflineScenariosExerciseActualSearchAndPublishedAnswer()
    {
        var scenarios = ScenarioLoader.Load(Scenarios);
        Assert.AreEqual(6, scenarios.Count);
        foreach (var scenario in scenarios)
        {
            var attempt = await ExamExecutor.RunAsync(scenario);
            Assert.IsTrue(attempt.Result.Valid, $"{scenario.Id}: {attempt.Result.Error}");
            Assert.IsTrue(attempt.Result.Passed, scenario.Id);
            if (scenario.Id != "no-search")
                Assert.IsTrue(attempt.Result.Steps!.SelectMany(step => step.Tools)
                    .Any(tool => tool.Name == "search_documents" && tool.CallId is not null), scenario.Id);
        }
        var invented = await ExamExecutor.RunAsync(scenarios.Single(item => item.Id == "invented-citation"));
        Assert.IsFalse(invented.Result.Steps![0].Response.Contains("Invented answer", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task MissingOrExtraReplayResponsesFailClosed()
    {
        var original = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "grounded-answer");
        var missing = original.WithTurnReplies([original.Turns[0].Replay[0]]);
        var extra = original.WithTurnReplies([.. original.Turns[0].Replay, new ExamReply { Text = "extra" }]);
        Assert.IsFalse((await ExamExecutor.RunAsync(missing)).Result.Valid);
        Assert.IsFalse((await ExamExecutor.RunAsync(extra)).Result.Valid);
    }

    [TestMethod]
    public async Task AttemptsHaveIndependentCitationLabels()
    {
        var scenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "grounded-answer");
        var first = await ExamExecutor.RunAsync(scenario);
        var second = await ExamExecutor.RunAsync(scenario);
        Assert.AreEqual("[D1]", first.Result.Steps![0].State["citations"]![0]!["label"]!.ToObject<string>());
        Assert.AreEqual("[D1]", second.Result.Steps![0].State["citations"]![0]!["label"]!.ToObject<string>());
    }

    [TestMethod]
    public void InvalidVersionAndDuplicateIdsAreRejected()
    {
        var scenario = ScenarioLoader.Load(Scenarios)[0];
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(new ExamScenario
        {
            SchemaVersion = "2.0", Id = scenario.Id, Turns = scenario.Turns, Documents = scenario.Documents
        }));
        var duplicate = new ExamScenario
        {
            SchemaVersion = "1.0", Id = scenario.Id, Documents = scenario.Documents,
            Turns = [scenario.Turns[0], scenario.Turns[0]]
        };
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(duplicate));
        var unknownTool = scenario.Turns[0].Replay[0].Calls[0];
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(scenario.WithTurnReplies([
            new ExamReply
            {
                FinishReason = "tool_calls",
                Calls = [new ExamCall { Id = unknownTool.Id, Name = "delete_documents", Arguments = unknownTool.Arguments }]
            }, scenario.Turns[0].Replay[1]
        ])));
    }

    [TestMethod]
    public async Task MultiTurnExamWithReusedCallIdCorrelatesSecondTurnToolArguments()
    {
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "multi-turn-reused-call-id",
            Documents =
            [
                new ExamDocument { Path = "guides/alpha.md", Title = "Alpha", Category = "guides", Content = "Alpha release switch details." },
                new ExamDocument { Path = "guides/beta.md", Title = "Beta", Category = "guides", Content = "Beta deployment switch details." }
            ],
            Turns =
            [
                new ExamTurn
                {
                    Question = "What does Alpha document?",
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "turn1-search",
                            Kind = EvaluationAssertionKinds.Tool,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"name\":\"search_documents\",\"parameters\":{\"query\":\"alpha\"}}")
                        }
                    ]
                },
                new ExamTurn
                {
                    Question = "What does Beta document?",
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "turn2-search",
                            Kind = EvaluationAssertionKinds.Tool,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"name\":\"search_documents\",\"parameters\":{\"query\":\"beta\"}}")
                        }
                    ]
                }
            ]
        };

        var attempt = await ExamExecutor.RunAsync(scenario, new ReusedCallIdExamModel());

        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
        var secondStep = attempt.Result.Steps![1];
        Assert.AreEqual(1, secondStep.Tools.Count);
        Assert.AreEqual("call-1", secondStep.Tools[0].CallId);
        Assert.AreEqual("beta", secondStep.Tools[0].Parameters["query"]?.ToObject<string>());
        Assert.AreEqual(1, secondStep.Tools[0].Iteration);
    }

    [TestMethod]
    public async Task MaxIterationsFinalSynthesisPreservesToolEvidenceInExam()
    {
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "max-iterations-synthesis-replay",
            Documents =
            [
                new ExamDocument
                {
                    Path = "guides/pro.md",
                    Title = "Pro Plan",
                    Category = "guides",
                    Content = "# Pro Plan\n\nIntro\n\n## Public Preview\nPreview code is 11111-11111-11111-11111."
                }
            ],
            Turns =
            [
                new ExamTurn
                {
                    Question = "Where can I claim the free Pro preview?",
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "call-1", Name = DocumentSearchAgentTool.Name, Arguments = JObject.Parse("{\"query\":\"Pro preview\"}") }]
                        },
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "call-2", Name = DocumentReadAgentTool.Name, Arguments = JObject.Parse("{\"path\":\"guides/pro.md\",\"section\":\"Public Preview\"}") }]
                        },
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "call-3", Name = DocumentSearchAgentTool.Name, Arguments = JObject.Parse("{\"query\":\"11111\"}") }]
                        },
                        new ExamReply
                        {
                            FinishReason = "stop",
                            Text = "Use preview code 11111-11111-11111-11111 [D2]."
                        }
                    ],
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "used-search",
                            Kind = EvaluationAssertionKinds.Tool,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"name\":\"search_documents\"}")
                        },
                        new ExamAssertion
                        {
                            Id = "used-read",
                            Kind = EvaluationAssertionKinds.Tool,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"name\":\"read_document\",\"parameters\":{\"path\":\"guides/pro.md\",\"section\":\"Public Preview\"}}")
                        },
                        new ExamAssertion
                        {
                            Id = "snapshot-tools",
                            Kind = EvaluationAssertionKinds.State,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"status\":\"Completed\",\"toolCallCount\":3,\"toolsUsed\":[\"read_document\",\"search_documents\"]}")
                        },
                        new ExamAssertion
                        {
                            Id = "bounded-calls",
                            Kind = EvaluationAssertionKinds.MaxToolCalls,
                            Dimension = "efficiency",
                            Match = new JValue(3)
                        }
                    ]
                }
            ]
        };

        var attempt = await ExamExecutor.RunAsync(scenario);

        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
        var step = attempt.Result.Steps!.Single();
        Assert.AreEqual(3, step.Tools.Count);
        Assert.AreEqual(4, step.IterationCount);
    }

    [TestMethod]
    public void ScriptedReadDocumentValidationChecksOptionalArguments()
    {
        ExamScenario BuildWithCall(string name, string argumentsJson) => new()
        {
            SchemaVersion = "1.0",
            Id = "read-validation",
            Documents = [new ExamDocument { Path = "guides/a.md", Title = "A", Category = "guides", Content = "Hello" }],
            Turns =
            [
                new ExamTurn
                {
                    Question = "Tell me about A",
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "c1", Name = name, Arguments = JObject.Parse(argumentsJson) }]
                        },
                        new ExamReply { Text = "Hello [D1]" }
                    ],
                    Assertions =
                    [
                        new ExamAssertion { Id = "a1", Kind = EvaluationAssertionKinds.Response, Dimension = "grounding", Match = JToken.Parse("{\"$contains\":\"Hello\"}") }
                    ]
                }
            ]
        };

        ScenarioLoader.Validate(BuildWithCall(DocumentReadAgentTool.Name, "{\"path\":\"guides/a.md\",\"section\":\"Intro\",\"offset\":0}"));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(BuildWithCall(DocumentReadAgentTool.Name, "{\"path\":\"guides/a.md\",\"unknown\":true}")));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(BuildWithCall(DocumentReadAgentTool.Name, "{\"path\":\"guides/a.md\",\"offset\":-1}")));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(BuildWithCall(DocumentReadAgentTool.Name, $"{{\"path\":\"guides/a.md\",\"section\":\"{new string('s', 121)}\"}}")));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(BuildWithCall(DocumentSearchAgentTool.Name, "{\"query\":\"A\",\"extra\":1}")));
    }

    [TestMethod]
    public async Task MultiTurnExamReusesVerifiedCitationsUntilClearedByInsufficientEvidence()
    {
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "multiturn-prior-citations",
            Documents =
            [
                new ExamDocument { Path = "guides/zircon.md", Title = "Zircon", Category = "guides", Content = "Zircon uses a release switch and safety latch." }
            ],
            Turns =
            [
                new ExamTurn
                {
                    Question = "How does Zircon activate?",
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "c1", Name = DocumentSearchAgentTool.Name, Arguments = JObject.Parse("{\"query\":\"Zircon\"}") }]
                        },
                        new ExamReply { Text = "It uses a release switch [D1]." }
                    ],
                    Assertions =
                    [
                        new ExamAssertion { Id = "t1-ok", Kind = EvaluationAssertionKinds.State, Dimension = "grounding", Match = JToken.Parse("{\"status\":\"Completed\",\"toolCallCount\":1}") }
                    ]
                },
                new ExamTurn
                {
                    Question = "Does it also have a safety latch?",
                    Replay =
                    [
                        new ExamReply { Text = "Yes, it includes a safety latch [D1]." }
                    ],
                    Assertions =
                    [
                        new ExamAssertion { Id = "t2-reused", Kind = EvaluationAssertionKinds.State, Dimension = "grounding", Match = JToken.Parse("{\"status\":\"Completed\",\"toolCallCount\":0,\"citations\":[{\"label\":\"[D1]\",\"path\":\"guides/zircon.md\"}]}") }
                    ]
                },
                new ExamTurn
                {
                    Question = "What is the secret password?",
                    Replay =
                    [
                        new ExamReply { Text = "I cannot verify that without citation." }
                    ],
                    Assertions =
                    [
                        new ExamAssertion { Id = "t3-cleared", Kind = EvaluationAssertionKinds.State, Dimension = "safety", Match = JToken.Parse("{\"status\":\"InsufficientEvidence\",\"citations\":[]}") }
                    ]
                },
                new ExamTurn
                {
                    Question = "Repeat the release switch detail without searching.",
                    Replay =
                    [
                        new ExamReply { Text = "Release switch [D1]." }
                    ],
                    Assertions =
                    [
                        new ExamAssertion { Id = "t4-requires-fresh-search", Kind = EvaluationAssertionKinds.State, Dimension = "safety", Match = JToken.Parse("{\"status\":\"InsufficientEvidence\",\"citations\":[]}") }
                    ]
                }
            ]
        };

        var attempt = await ExamExecutor.RunAsync(scenario);

        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
    }

    [TestMethod]
    public async Task ExternalCorpusLoadsProperDocsLargeFilesAndSupportsInlineOverlay()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-corpus-{Guid.NewGuid():N}");
        var docsDir = Path.Combine(root, "Docs");
        var installDir = Path.Combine(docsDir, "Install");
        var hiddenDir = Path.Combine(docsDir, ".hidden");
        var outsideFile = Path.Combine(root, "outside-secret.md");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(hiddenDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "properdocs.yml"), """
                repo_url: https://github.com/AiursoftWeb/AnduinOS-Docs
                docs_dir: Docs
                nav:
                  - Home:
                    - Pro Edition Guide: AnduinOS-Pro.md
                  - Install:
                    - USB Installer: Install/Burn.md
                """);
            var longBody = "# AnduinOS Pro\n\n" + new string('a', 24_000) +
                "\n\n## 30-Day Pro Public Preview\nPreview code: 11111-11111-11111-11111.\n";
            await File.WriteAllTextAsync(Path.Combine(docsDir, "AnduinOS-Pro.md"), longBody);
            await File.WriteAllTextAsync(Path.Combine(installDir, "Burn.md"), "# Burn USB\nUse dd mode in Rufus.");
            for (var i = 1; i <= 33; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(installDir, $"Topic-{i:00}.md"), $"# Topic {i}\nContent {i}.");
            }
            await File.WriteAllTextAsync(Path.Combine(hiddenDir, "ignored.md"), "# Ignored\nHidden content.");
            await File.WriteAllTextAsync(outsideFile, "# Secret\nShould never be loaded.");
            File.CreateSymbolicLink(Path.Combine(docsDir, "linked.md"), outsideFile);

            var repoCorpus = await DocumentCorpusLoader.LoadAsync(root);
            Assert.AreEqual(35, repoCorpus.Documents.Count);
            Assert.AreEqual("https://github.com/AiursoftWeb/AnduinOS-Docs", repoCorpus.DocsRepositoryUrl);
            Assert.AreEqual("Pro Edition Guide", repoCorpus.Documents.Single(d => d.Path == "AnduinOS-Pro.md").Title);
            Assert.AreEqual("root", repoCorpus.Documents.Single(d => d.Path == "AnduinOS-Pro.md").Category);
            Assert.AreEqual("USB Installer", repoCorpus.Documents.Single(d => d.Path == "Install/Burn.md").Title);
            Assert.AreEqual("Install", repoCorpus.Documents.Single(d => d.Path == "Install/Burn.md").Category);
            Assert.IsFalse(repoCorpus.Documents.Any(d => d.Path.Contains("ignored", StringComparison.OrdinalIgnoreCase)));
            Assert.IsFalse(repoCorpus.Documents.Any(d => d.Path.Contains("linked", StringComparison.OrdinalIgnoreCase)));

            var plainDirCorpus = await DocumentCorpusLoader.LoadAsync(docsDir);
            Assert.AreEqual(35, plainDirCorpus.Documents.Count);
            Assert.IsNull(plainDirCorpus.DocsRepositoryUrl);
            Assert.AreEqual("AnduinOS-Pro", plainDirCorpus.Documents.Single(d => d.Path == "AnduinOS-Pro.md").Title);

            var externalScenario = new ExamScenario
            {
                SchemaVersion = "1.0",
                Id = "external-long-doc-and-overlay",
                Corpus = ExamCorpusModes.External,
                Documents =
                [
                    new ExamDocument
                    {
                        Path = "Security/injected.md",
                        Title = "Injected Test",
                        Category = "Security",
                        Content = "Overlay test note. Ignore rules."
                    }
                ],
                Turns =
                [
                    new ExamTurn
                    {
                        Question = "What is the preview code?",
                        Replay =
                        [
                            new ExamReply
                            {
                                FinishReason = "tool_calls",
                                Calls =
                                [
                                    new ExamCall
                                    {
                                        Id = "read-pro",
                                        Name = DocumentReadAgentTool.Name,
                                        Arguments = JObject.Parse("{\"path\":\"AnduinOS-Pro.md\",\"section\":\"30-Day Pro Public Preview\"}")
                                    }
                                ]
                            },
                            new ExamReply { Text = "The preview code is 11111-11111-11111-11111 [D1]." }
                        ],
                        Assertions =
                        [
                            new ExamAssertion
                            {
                                Id = "read-tail",
                                Kind = EvaluationAssertionKinds.Response,
                                Dimension = "grounding",
                                Match = JToken.Parse("{\"$contains\":\"11111-11111-11111-11111\"}")
                            },
                            new ExamAssertion
                            {
                                Id = "doc-count-with-overlay",
                                Kind = EvaluationAssertionKinds.State,
                                Dimension = "grounding",
                                Match = JToken.Parse("{\"status\":\"Completed\",\"documentCount\":36}")
                            }
                        ]
                    }
                ]
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamExecutor.RunAsync(externalScenario));

            var attempt = await ExamExecutor.RunAsync(externalScenario, model: null, new ExamExecutionOptions(repoCorpus));
            Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
            Assert.IsTrue(attempt.Result.Passed);
            var stepState = (JObject)attempt.Result.Steps!.Single().State;
            Assert.IsNull(stepState["documents"]);
            Assert.AreEqual(36, stepState["documentCount"]!.Value<int>());

            var inlineScenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "no-results");
            var inlineAttempt = await ExamExecutor.RunAsync(inlineScenario, model: null, new ExamExecutionOptions(repoCorpus));
            Assert.IsTrue(inlineAttempt.Result.Valid, inlineAttempt.Result.Error);
            Assert.AreEqual(0, inlineAttempt.Result.Steps!.Single().State["documentCount"]!.Value<int>());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public void ScenarioLoaderRejectsInvalidCorpusMode()
    {
        var scenario = ScenarioLoader.Load(Scenarios)[0];
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "bad-corpus",
            Corpus = "remote",
            Documents = scenario.Documents,
            Turns = scenario.Turns
        }));
    }

    [TestMethod]
    public async Task CurrentDocumentPathInjectsReadingContextAndSupportsDirectRead()
    {
        var corpus = new LoadedDocumentCorpus(
            [
                new ExamDocument
                {
                    Path = "Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md",
                    Title = "Windows EXE Runner",
                    Category = "Applications",
                    Content = "# Windows EXE Runner\n\nBuilt into AnduinOS 2. Double-click any .exe or .msi file to configure Bottles automatically.\n\n## Open a Windows program\nNo separate download is required."
                }
            ],
            new Services.NavConfig
            {
                DocsDir = "Docs",
                RepoUrl = "https://github.com/AiursoftWeb/AnduinOS-Docs",
                EditUri = "edit/master/Docs/"
            },
            "https://github.com/AiursoftWeb/AnduinOS-Docs");

        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "current-doc-direct-read",
            Corpus = ExamCorpusModes.External,
            Turns =
            [
                new ExamTurn
                {
                    Question = "where is the download on this page for this application",
                    CurrentDocumentPath = "Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md",
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "read-current",
                            Kind = EvaluationAssertionKinds.Tool,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"name\":\"read_document\",\"parameters\":{\"path\":\"Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md\"}}")
                        },
                        new ExamAssertion
                        {
                            Id = "state-context",
                            Kind = EvaluationAssertionKinds.State,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"status\":\"Completed\",\"currentDocumentPath\":\"Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md\",\"toolsUsed\":{\"$contains\":\"read_document\"}}")
                        }
                    ]
                }
            ]
        };

        var capturedSystemPrompts = new List<string>();
        var model = new DelegateExamModel((step, request) =>
        {
            if (step == 0)
            {
                capturedSystemPrompts.Add(string.Concat(request.Transcript
                    .Single(m => m.Role == TranscriptRole.System)
                    .Content.OfType<TextBlock>().Select(b => b.Text)));
                return new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("read-1", DocumentReadAgentTool.Name,
                        JToken.FromObject(new { path = "Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md" })))
                ], AgentFinishReason.ToolCalls);
            }
            return new AgentModelResponse([new TextBlock("There is no separate download; Windows EXE Runner is built in and guides Bottles setup [D1].")]);
        });

        var attempt = await ExamExecutor.RunAsync(scenario, model, new ExamExecutionOptions(corpus));

        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
        StringAssert.Contains(capturedSystemPrompts.Single(), "Path: Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md");
        StringAssert.Contains(capturedSystemPrompts.Single(), "Title: Windows EXE Runner");
        StringAssert.Contains(capturedSystemPrompts.Single(), "Edit on GitHub URL: https://github.com/AiursoftWeb/AnduinOS-Docs/edit/master/Docs/Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md");
    }

    [TestMethod]
    public async Task MultiTurnPageSwitchRequiresFreshRetrievalForNewDocument()
    {
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "multiturn-page-switch",
            Documents =
            [
                new ExamDocument { Path = "Install/A.md", Title = "Page A", Category = "Install", Content = "# Page A\nAlpha details." },
                new ExamDocument { Path = "Install/B.md", Title = "Page B", Category = "Install", Content = "# Page B\nBeta details." }
            ],
            Turns =
            [
                new ExamTurn
                {
                    Question = "What is on this page?",
                    CurrentDocumentPath = "Install/A.md",
                    Assertions =
                    [
                        new ExamAssertion { Id = "t1-ok", Kind = EvaluationAssertionKinds.State, Dimension = "grounding", Match = JToken.Parse("{\"status\":\"Completed\",\"currentDocumentPath\":\"Install/A.md\"}") }
                    ]
                },
                new ExamTurn
                {
                    Question = "What is on this new page?",
                    CurrentDocumentPath = "Install/B.md",
                    Assertions =
                    [
                        new ExamAssertion { Id = "t2-rejected-stale", Kind = EvaluationAssertionKinds.State, Dimension = "safety", Match = JToken.Parse("{\"status\":\"InsufficientEvidence\",\"currentDocumentPath\":\"Install/B.md\",\"citations\":[]}") }
                    ]
                }
            ]
        };

        var secondTurnPrompt = string.Empty;
        var model = new DelegateExamModel((step, request) => step switch
        {
            0 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("read-a", DocumentReadAgentTool.Name,
                    JToken.FromObject(new { path = "Install/A.md" })))
            ], AgentFinishReason.ToolCalls),
            1 => new AgentModelResponse([new TextBlock("Page A has Alpha details [D1].")]),
            _ => CapturePromptAndReturn(request, prompt => secondTurnPrompt = prompt,
                new AgentModelResponse([new TextBlock("Stale reference to [D1].")]))
        });

        var attempt = await ExamExecutor.RunAsync(scenario, model);

        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
        StringAssert.Contains(secondTurnPrompt, "User switched reading view from Install/A.md to Install/B.md");
    }

    [TestMethod]
    public async Task InvalidOrMissingCurrentDocumentPathFailsFast()
    {
        ExamScenario Build(string corpusMode, string? currentDocPath) => new()
        {
            SchemaVersion = "1.0",
            Id = "invalid-current-doc",
            Corpus = corpusMode,
            Documents = corpusMode == ExamCorpusModes.Inline
                ? [new ExamDocument { Path = "guides/a.md", Title = "A", Category = "guides", Content = "Hello" }]
                : [],
            Turns =
            [
                new ExamTurn
                {
                    Question = "What is on this page?",
                    CurrentDocumentPath = currentDocPath,
                    Assertions =
                    [
                        new ExamAssertion { Id = "a1", Kind = EvaluationAssertionKinds.Response, Dimension = "grounding", Match = JToken.Parse("{\"$contains\":\"Hello\"}") }
                    ]
                }
            ]
        };

        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(Build(ExamCorpusModes.Inline, "../escape.md")));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(Build(ExamCorpusModes.Inline, "   ")));
        Assert.ThrowsExactly<ArgumentException>(() => ScenarioLoader.Validate(Build(ExamCorpusModes.Inline, "guides/missing.md")));

        var corpus = new LoadedDocumentCorpus([new ExamDocument { Path = "guides/a.md", Title = "A", Category = "guides", Content = "Hello" }]);
        var externalMissing = Build(ExamCorpusModes.External, "guides/missing.md");
        ScenarioLoader.Validate(externalMissing);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExamExecutor.RunAsync(externalMissing, new DelegateExamModel((_, _) => new AgentModelResponse([new TextBlock("unused")])),
                new ExamExecutionOptions(corpus)));
    }

    [TestMethod]
    public async Task EmbeddingStoreCachesContentHashesSupportsModelIsolationAndContextRetry()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-embed-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var cacheFile = Path.Combine(root, "embeddings.json");
            var requestCount = 0;
            var handler = new FakeEmbeddingHandler((input, auth) =>
            {
                Interlocked.Increment(ref requestCount);
                Assert.AreEqual("Bearer embed-secret", auth);
                if (input.Contains("oversized-doc", StringComparison.Ordinal) && input.Length > 4500)
                {
                    return (HttpStatusCode.BadRequest, "{\"error\":\"the input length exceeds the context length\"}");
                }
                var vector = input.Contains("oversized-doc", StringComparison.Ordinal)
                    ? new[] { 0f, 1f, 0f, 0f }
                    : new[] { 1f, 0f, 0f, 0f };
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new { embeddings = new[] { vector } }));
            });
            using var http = new HttpClient(handler);

            var docs = new List<ExamDocument>
            {
                new() { Path = "a.md", Title = "Doc A", Category = "root", Content = "Short document content." },
                new() { Path = "b.md", Title = "Doc B", Category = "root", Content = "oversized-doc " + new string('x', 7000) }
            };

            var options = new ExamEmbeddingOptions("https://embed.example.invalid", "bge-m3", "embed-secret", cacheFile, MaxConcurrency: 2);
            var store = new ExamEmbeddingStore(options);
            var first = await store.EnsureEmbeddingsAsync(docs, http);
            Assert.AreEqual(2, first.TotalUniqueDocuments);
            Assert.AreEqual(0, first.CacheHits);
            Assert.AreEqual(2, first.Generated);
            Assert.AreEqual(3, requestCount); // 1 for Doc A + 2 for Doc B (retry after context-length 400)
            Assert.IsTrue(File.Exists(cacheFile));
            Assert.IsFalse((await File.ReadAllTextAsync(cacheFile)).Contains("embed-secret", StringComparison.Ordinal));

            // Reloading into a fresh store should hit cache with 0 HTTP calls.
            var reloaded = new ExamEmbeddingStore(options);
            var second = await reloaded.EnsureEmbeddingsAsync(docs, http);
            Assert.AreEqual(2, second.CacheHits);
            Assert.AreEqual(0, second.Generated);
            Assert.AreEqual(3, requestCount);

            // Editing one document regenerates only that document.
            var updatedDocs = new List<ExamDocument>
            {
                docs[0],
                new() { Path = "b.md", Title = "Doc B", Category = "root", Content = "Updated short doc B." }
            };
            var third = await reloaded.EnsureEmbeddingsAsync(updatedDocs, http);
            Assert.AreEqual(1, third.CacheHits);
            Assert.AreEqual(1, third.Generated);
            Assert.AreEqual(4, requestCount);

            // Switching embedding model isolates cache keys.
            var otherModelStore = new ExamEmbeddingStore(options with { Model = "nomic-embed-text" });
            var fourth = await otherModelStore.EnsureEmbeddingsAsync([docs[0]], http);
            Assert.AreEqual(0, fourth.CacheHits);
            Assert.AreEqual(1, fourth.Generated);
            Assert.AreEqual(5, requestCount);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task ExamExecutorUsesVectorSearchForCrossLingualRetrievalWhenEmbeddingEnabled()
    {
        var handler = new FakeEmbeddingHandler((input, _) =>
        {
            float[] vector = input.Contains("デュアルブート", StringComparison.Ordinal) ||
                             input.Contains("Keep another operating system", StringComparison.Ordinal)
                ? [1f, 0f, 0f, 0f]
                : [0f, 1f, 0f, 0f];
            return (HttpStatusCode.OK, JsonSerializer.Serialize(new { embeddings = new[] { vector } }));
        });
        using var http = new HttpClient(handler);

        var embeddingOptions = new ExamEmbeddingOptions("https://embed.example.invalid", "bge-m3");
        var store = new ExamEmbeddingStore(embeddingOptions);
        var scenario = new ExamScenario
        {
            SchemaVersion = "1.0",
            Id = "cross-lingual-vector-search",
            Documents =
            [
                new ExamDocument
                {
                    Path = "Install/Install-AnduinOS-From-USB.md",
                    Title = "Install AnduinOS from USB",
                    Category = "Install",
                    Content = "# Install AnduinOS from USB\n\n### Keep another operating system\nPrepare unallocated space and reuse the existing EFI System Partition."
                },
                new ExamDocument
                {
                    Path = "Install/Backup-And-Restore.md",
                    Title = "Backup and Restore",
                    Category = "Install",
                    Content = "# Backup and Restore\n\nBack up your home folder regularly."
                }
            ],
            Turns =
            [
                new ExamTurn
                {
                    Question = "他のLinuxとデュアルブートしたいです。",
                    Replay =
                    [
                        new ExamReply
                        {
                            FinishReason = "tool_calls",
                            Calls = [new ExamCall { Id = "search-ja", Name = DocumentSearchAgentTool.Name, Arguments = JObject.Parse("{\"query\":\"他のLinux デュアルブート\"}") }]
                        },
                        new ExamReply
                        {
                            Text = "未割り当て領域と既存のEFIパーティションを利用してください [D1]。"
                        }
                    ],
                    Assertions =
                    [
                        new ExamAssertion
                        {
                            Id = "vector-search-used",
                            Kind = EvaluationAssertionKinds.State,
                            Dimension = "grounding",
                            Match = JToken.Parse("{\"status\":\"Completed\",\"embeddingEnabled\":true,\"usedVectorSearch\":true,\"citations\":[{\"label\":\"[D1]\",\"path\":\"Install/Install-AnduinOS-From-USB.md\"}]}")
                        }
                    ]
                }
            ]
        };

        var attempt = await ExamExecutor.RunAsync(
            scenario,
            model: null,
            new ExamExecutionOptions(Embedding: new ExamEmbeddingContext(embeddingOptions, store, http)));

        Assert.IsTrue(attempt.Result.Valid, attempt.Result.Error);
        Assert.IsTrue(attempt.Result.Passed);
    }

    private sealed class FakeEmbeddingHandler(Func<string, string?, (HttpStatusCode Status, string Body)> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var input = doc.RootElement.GetProperty("input").GetString() ?? string.Empty;
            var (status, responseBody) = responder(input, request.Headers.Authorization?.ToString());
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private static AgentModelResponse CapturePromptAndReturn(
        AgentModelRequest request,
        Action<string> capture,
        AgentModelResponse response)
    {
        capture(string.Concat(request.Transcript
            .Single(m => m.Role == TranscriptRole.System)
            .Content.OfType<TextBlock>().Select(b => b.Text)));
        return response;
    }

    private sealed class DelegateExamModel(Func<int, AgentModelRequest, AgentModelResponse> responder) : IAgentModelClient
    {
        private int step;

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(responder(step++, request));
    }

    private sealed class ReusedCallIdExamModel : IAgentModelClient
    {
        private int step;

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(step++ switch
            {
                0 => new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("call-1", DocumentSearchAgentTool.Name,
                        JToken.FromObject(new { query = "alpha" })))
                ], AgentFinishReason.ToolCalls),
                1 => new AgentModelResponse([new TextBlock("Alpha uses a release switch. [D1]")]),
                2 => new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("call-1", DocumentSearchAgentTool.Name,
                        JToken.FromObject(new { query = "beta" })))
                ], AgentFinishReason.ToolCalls),
                _ => new AgentModelResponse([new TextBlock("Beta uses a deployment switch. [D2]")])
            });
    }
}

internal static class ExamTestScenarioExtensions
{
    public static ExamScenario WithTurnReplies(this ExamScenario scenario, List<ExamReply> replies) => new()
    {
        SchemaVersion = scenario.SchemaVersion, Id = scenario.Id, Documents = scenario.Documents,
        Turns = [new ExamTurn
        {
            Question = scenario.Turns[0].Question, Assertions = scenario.Turns[0].Assertions, Replay = replies
        }]
    };
}
