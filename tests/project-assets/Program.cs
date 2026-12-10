return args switch
{
    [] => ProjectAssetTests.Run(),
    ["--inspector-icons-reload", var sdk, var hash, var project, var module] => InspectorIconReloadTests.Run(sdk, hash, project, module),
    ["--atlas-authoring", var sdk, var hash, var work] => AtlasAuthoringTests.Run(sdk, hash, work),
    ["--atlas-animation-playback", var sdk, var hash, var work] => AtlasAuthoringTests.Run(sdk, hash, work, exerciseAnimation: true),
    ["--atlas-animation", var work] => AtlasAnimationTests.Run(work),
    ["--spritesheet-builder", var sdk, var hash, var work] => SpritesheetBuilderTests.Run(sdk, hash, work),
    ["--prefab-authoring", var sdk, var hash, var work] => PrefabAuthoringTests.Run(sdk, hash, work),
    ["--prefab-authoring", var sdk, var hash, var work, var samples] => PrefabAuthoringTests.Run(sdk, hash, work, samples),
    ["--check-shipping-capture", var work, var capture] => CheckShippingCapture(work, capture),
    _ => 2,
};

static int CheckShippingCapture(string work, string capture)
{
    SpritesheetBuilderTests.CheckSpritePixels(work, capture, false);
    return 0;
}
