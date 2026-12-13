namespace Musicthingy.Settings.Definitions;

public class AutoPlayOnStartupSetting : BaseSetting<bool>
{
    public override string Key => "AutoPlayOnStartup";
    public override string Title => "Auto-Play on Startup";
    public override string Icon => "circle_play_icon.png";
    protected override string GetBaseDescription() => "Start playing the last track automatically when the app opens.";
    public override SettingCategory Category => SettingCategory.Playback;
    public override bool DefaultValue => false;
}
