using MCM.Abstractions.Attributes;
using MCM.Abstractions.Attributes.v2;
using MCM.Abstractions.Base.Global;

namespace SlaveSystemPlus
{
    internal sealed class SlaveModSettings : AttributeGlobalSettings<SlaveModSettings>
    {
        private bool _enableDiagnosticLogs;

        public override string Id => "SlaveSystemPlus_v1";
        public override string DisplayName => "Slave System Plus";
        public override string FolderName => "SlaveSystemPlus";
        public override string FormatType => "json";

        [SettingPropertyBool(
            "Enable diagnostic logs",
            Order = 1,
            RequireRestart = false,
            HintText = "Writes detailed diagnostic logs to the Slave System Plus module folder.")]
        [SettingPropertyGroup("Diagnostics")]
        public bool EnableDiagnosticLogs
        {
            get => _enableDiagnosticLogs;
            set
            {
                if (_enableDiagnosticLogs == value)
                    return;

                _enableDiagnosticLogs = value;
                OnPropertyChanged();
                SlaveModLog.OnSettingChanged(value);
            }
        }
    }
}
