using System;
using System.Collections.Generic;
using CoreAI.Look;
using NUnit.Framework;
using VContainer;

namespace CoreAI.Tests.EditMode
{
    /// <summary>
    /// The look block's composition and lifecycle: every service is replaceable (settings overrides and
    /// host registrations made first), the default applier falls back without a render-pipeline assembly,
    /// and the entry point applies on start and on every change, publishes the options to the Hub, and
    /// reverts on dispose. <see cref="LookMode.Off"/> does nothing at all.
    /// </summary>
    public sealed class CoreAiLookCompositionEditModeTests
    {
        private Func<ICoreAiLookApplier> _savedPipelineDefault;

        [SetUp]
        public void SetUp()
        {
            _savedPipelineDefault = CoreAiLookApplierRegistry.PipelineDefault;
            CoreAiGraphicsUi.Service = null;
        }

        [TearDown]
        public void TearDown()
        {
            CoreAiLookApplierRegistry.RegisterPipelineDefault(factory: _savedPipelineDefault);
            CoreAiGraphicsUi.Service = null;
        }

        [Test]
        public void Services_UseTheSettingsOverrides()
        {
            RecordingApplier applier = new();
            InMemoryGraphicsOptionsStore store = new();
            CoreAiLookSettings settings = new() { ApplierOverride = applier, StoreOverride = store };
            ContainerBuilder builder = new();

            builder.RegisterCoreAiLookServices(settings: settings);
            using IObjectResolver container = builder.Build();
            IGraphicsOptionsService service = container.Resolve<IGraphicsOptionsService>();
            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));

            Assert.AreSame(expected: applier, actual: container.Resolve<ICoreAiLookApplier>());
            Assert.AreSame(expected: settings, actual: container.Resolve<CoreAiLookSettings>());
            Assert.AreSame(expected: store, actual: container.Resolve<IGraphicsOptionsStore>());
            Assert.AreEqual(expected: 1, actual: store.SaveCount,
                message: "the service writes through the replaced store");
        }

        [Test]
        public void Services_HostRegistrationsMadeFirst_Win()
        {
            RecordingApplier hostApplier = new();
            InMemoryGraphicsOptionsStore hostStore = new();
            FixedOptionsService hostService = new();
            ContainerBuilder builder = new();
            builder.RegisterInstance<ICoreAiLookApplier>(instance: hostApplier);
            builder.RegisterInstance<IGraphicsOptionsStore>(instance: hostStore);
            builder.RegisterInstance<IGraphicsOptionsService>(instance: hostService);

            builder.RegisterCoreAiLookServices(settings: new CoreAiLookSettings
                { ApplierOverride = new RecordingApplier() });
            using IObjectResolver container = builder.Build();

            Assert.AreSame(expected: hostApplier, actual: container.Resolve<ICoreAiLookApplier>());
            Assert.AreSame(expected: hostStore, actual: container.Resolve<IGraphicsOptionsStore>());
            Assert.AreSame(expected: hostService, actual: container.Resolve<IGraphicsOptionsService>());
        }

        [Test]
        public void DefaultApplier_WithoutAPipelineAssembly_IsTheRenderSettingsApplier()
        {
            CoreAiLookApplierRegistry.RegisterPipelineDefault(factory: null);
            ContainerBuilder builder = new();

            builder.RegisterCoreAiLookServices(
                settings: new CoreAiLookSettings { StoreOverride = new InMemoryGraphicsOptionsStore() });
            using IObjectResolver container = builder.Build();

            Assert.AreEqual(expected: typeof(RenderSettingsLookApplier),
                actual: container.Resolve<ICoreAiLookApplier>().GetType());
        }

        [Test]
        public void DefaultApplier_ComesFromTheRegisteredPipelineFactory()
        {
            RecordingApplier pipelineApplier = new();
            CoreAiLookApplierRegistry.RegisterPipelineDefault(() => pipelineApplier);

            Assert.AreSame(expected: pipelineApplier, actual: CoreAiLookApplierRegistry.CreateDefault());

            CoreAiLookApplierRegistry.RegisterPipelineDefault(() => null);
            Assert.IsInstanceOf<RenderSettingsLookApplier>(actual: CoreAiLookApplierRegistry.CreateDefault(),
                message: "a pipeline factory that declines (pipeline not active) falls back");
        }

        [Test]
        public void RegisterCoreAiLook_AddsTheEntryPointOnce()
        {
            ContainerBuilder builder = new();
            CoreAiLookSettings settings = new();

            builder.RegisterCoreAiLook(settings: settings);
            builder.RegisterCoreAiLook(settings: new CoreAiLookSettings());

            Assert.IsTrue(condition: builder.Exists(type: typeof(CoreAiLookEntryPoint)));
            Assert.IsTrue(condition: builder.Exists(type: typeof(IGraphicsOptionsService),
                includeInterfaceTypes: true));
            Assert.IsTrue(condition: builder.Exists(type: typeof(ICoreAiLookApplier), includeInterfaceTypes: true));
        }

        [Test]
        public void EntryPoint_AppliesOnStartAndOnEveryChange_AndPublishesTheService()
        {
            RecordingApplier applier = new();
            GraphicsOptionsService service = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            CoreAiLookSettings settings = new() { Mode = LookMode.FillMissing };
            CoreAiLookEntryPoint entryPoint = new(options: service, applier: applier, settings: settings);

            entryPoint.Start();
            service.SetOptions(options: GraphicsOptions.Default.WithPostProcessing(value: false));

            Assert.AreEqual(expected: 2, actual: applier.Applied.Count);
            Assert.AreEqual(expected: LookMode.FillMissing, actual: applier.Applied[index: 0].Mode);
            Assert.IsTrue(condition: applier.Applied[index: 0].Options.PostProcessing);
            Assert.IsFalse(condition: applier.Applied[index: 1].Options.PostProcessing);
            Assert.IsNotNull(anObject: applier.Applied[index: 0].Profile,
                message: "the code-default profile is used without an asset");
            Assert.AreSame(expected: service, actual: CoreAiGraphicsUi.Service);

            entryPoint.Dispose();
        }

        [Test]
        public void EntryPoint_Dispose_RevertsAndWithdrawsTheService()
        {
            RecordingApplier applier = new();
            GraphicsOptionsService service = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            CoreAiLookEntryPoint entryPoint =
                new(options: service, applier: applier, settings: new CoreAiLookSettings());
            entryPoint.Start();

            entryPoint.Dispose();
            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));

            Assert.AreEqual(expected: 1, actual: applier.RevertCount);
            Assert.AreEqual(expected: 1, actual: applier.Applied.Count, message: "no apply after dispose");
            Assert.IsNull(anObject: CoreAiGraphicsUi.Service);
            Assert.IsFalse(condition: entryPoint.IsActive);
        }

        [Test]
        public void EntryPoint_ModeOff_ChangesNothing()
        {
            RecordingApplier applier = new();
            GraphicsOptionsService service = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            CoreAiLookEntryPoint entryPoint = new(options: service, applier: applier,
                settings: new CoreAiLookSettings { Mode = LookMode.Off });

            entryPoint.Start();
            service.SetOptions(options: GraphicsOptions.ForPreset(preset: GraphicsQualityPreset.Low));
            entryPoint.Dispose();

            Assert.IsEmpty(collection: applier.Applied);
            Assert.AreEqual(expected: 0, actual: applier.RevertCount);
            Assert.IsNull(anObject: CoreAiGraphicsUi.Service, message: "the Hub page shows 'managed by the game'");
        }

        [Test]
        public void EntryPoint_DoesNotWithdrawAServicePublishedByAnotherScope()
        {
            GraphicsOptionsService mine = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            GraphicsOptionsService other = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            CoreAiLookEntryPoint entryPoint = new(options: mine, applier: new RecordingApplier(),
                settings: new CoreAiLookSettings());
            entryPoint.Start();
            CoreAiGraphicsUi.Service = other;

            entryPoint.Dispose();

            Assert.AreSame(expected: other, actual: CoreAiGraphicsUi.Service);
        }

        [Test]
        public void EntryPoint_RequiresEveryDependency()
        {
            GraphicsOptionsService service = new(store: new InMemoryGraphicsOptionsStore(),
                platformDefaultPreset: GraphicsQualityPreset.High);
            Assert.Throws<ArgumentNullException>(() =>
                new CoreAiLookEntryPoint(options: null, applier: new RecordingApplier(),
                    settings: new CoreAiLookSettings()));
            Assert.Throws<ArgumentNullException>(() =>
                new CoreAiLookEntryPoint(options: service, applier: null, settings: new CoreAiLookSettings()));
            Assert.Throws<ArgumentNullException>(() =>
                new CoreAiLookEntryPoint(options: service, applier: new RecordingApplier(), settings: null));
        }

        [Test]
        public void PlatformDefault_IsMediumOnWebAndMobile_HighOnDesktop()
        {
            Assert.AreEqual(expected: GraphicsQualityPreset.Medium,
                actual: CoreAiGraphicsPlatform.DefaultPresetFor(platform: UnityEngine.RuntimePlatform.WebGLPlayer));
            Assert.AreEqual(expected: GraphicsQualityPreset.Medium,
                actual: CoreAiGraphicsPlatform.DefaultPresetFor(platform: UnityEngine.RuntimePlatform.Android));
            Assert.AreEqual(expected: GraphicsQualityPreset.High,
                actual: CoreAiGraphicsPlatform.DefaultPresetFor(platform: UnityEngine.RuntimePlatform.WindowsPlayer));
        }

        private sealed class RecordingApplier : ICoreAiLookApplier
        {
            public List<(CoreAiLookProfile Profile, ResolvedGraphicsOptions Options, LookMode Mode)> Applied { get; } =
                new();

            public int RevertCount { get; private set; }

            public void Apply(CoreAiLookProfile profile, ResolvedGraphicsOptions options, LookMode mode)
            {
                Applied.Add(item: (profile, options, mode));
            }

            public void Revert()
            {
                RevertCount++;
            }
        }

        private sealed class FixedOptionsService : IGraphicsOptionsService
        {
            public GraphicsOptions Options => GraphicsOptions.Default;

            public ResolvedGraphicsOptions Effective =>
                GraphicsOptionsResolver.PresetValues(preset: GraphicsQualityPreset.Low);

            public GraphicsQualityPreset PlatformDefaultPreset => GraphicsQualityPreset.Low;

            public bool LastSaveSucceeded => true;

            public event Action<ResolvedGraphicsOptions> Changed
            {
                add { }
                remove { }
            }

            public void SetOptions(GraphicsOptions options)
            {
            }

            public void ResetToDefaults()
            {
            }
        }
    }
}
