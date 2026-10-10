using System.Globalization;
using System.Resources;

namespace InsightaAI.Agent.Cli.Localization;

public static class CliStrings
{
    private static readonly ResourceManager Resources = new(
        "InsightaAI.Agent.Cli.Resources.CliStrings",
        typeof(CliStrings).Assembly);

    public static string Get(string name, CultureInfo? culture = null)
    {
        return Resources.GetString(name, culture ?? CultureInfo.CurrentUICulture) ?? name;
    }

    public static string Format(string name, params object?[] args)
    {
        return string.Format(CultureInfo.CurrentCulture, Get(name), args);
    }

    public static string SessionsDescription => Get(nameof(SessionsDescription));
    public static string SessionsListDescription => Get(nameof(SessionsListDescription));
    public static string SessionsDeleteDescription => Get(nameof(SessionsDeleteDescription));
    public static string SessionsDeleteSessionIdOption => Get(nameof(SessionsDeleteSessionIdOption));
    public static string SessionIdEmpty => Get(nameof(SessionIdEmpty));
    public static string SessionListEmpty => Get(nameof(SessionListEmpty));
    public static string ErrorPrefix => Get(nameof(ErrorPrefix));
    public static string SessionListFieldId => Get(nameof(SessionListFieldId));
    public static string SessionListFieldTitle => Get(nameof(SessionListFieldTitle));
    public static string SessionListFieldProvider => Get(nameof(SessionListFieldProvider));
    public static string SessionListFieldModel => Get(nameof(SessionListFieldModel));
    public static string SessionListFieldMessages => Get(nameof(SessionListFieldMessages));
    public static string SessionListFieldCreatedAt => Get(nameof(SessionListFieldCreatedAt));
    public static string SessionListPageFormat => Get(nameof(SessionListPageFormat));
    public static string SessionListPrevious => Get(nameof(SessionListPrevious));
    public static string SessionListNext => Get(nameof(SessionListNext));
    public static string SessionListQuit => Get(nameof(SessionListQuit));
    public static string SessionListContinueHint => Get(nameof(SessionListContinueHint));
    public static string CommonCancelled => Get(nameof(CommonCancelled));
    public static string CommonBack => Get(nameof(CommonBack));
    public static string CommonNone => Get(nameof(CommonNone));
    public static string CommonDefault => Get(nameof(CommonDefault));
    public static string CommonJsonOptionDescription => Get(nameof(CommonJsonOptionDescription));
    public static string ScopeGlobal => Get(nameof(ScopeGlobal));
    public static string ScopeProject => Get(nameof(ScopeProject));
    public static string ScopeOptionDescription => Get(nameof(ScopeOptionDescription));
    public static string ScopeOptionDescriptionWithDefault => Get(nameof(ScopeOptionDescriptionWithDefault));
    public static string McpDescription => Get(nameof(McpDescription));
    public static string McpListDescription => Get(nameof(McpListDescription));
    public static string McpAddDescription => Get(nameof(McpAddDescription));
    public static string McpRemoveDescription => Get(nameof(McpRemoveDescription));
    public static string McpNameArgumentDescription => Get(nameof(McpNameArgumentDescription));
    public static string McpTransportOptionDescription => Get(nameof(McpTransportOptionDescription));
    public static string McpCommandOptionDescription => Get(nameof(McpCommandOptionDescription));
    public static string McpArgsOptionDescription => Get(nameof(McpArgsOptionDescription));
    public static string McpUrlOptionDescription => Get(nameof(McpUrlOptionDescription));
    public static string McpDescriptionOptionDescription => Get(nameof(McpDescriptionOptionDescription));
    public static string McpListEmpty => Get(nameof(McpListEmpty));
    public static string McpListFieldName => Get(nameof(McpListFieldName));
    public static string McpListFieldTransport => Get(nameof(McpListFieldTransport));
    public static string McpListFieldEndpoint => Get(nameof(McpListFieldEndpoint));
    public static string McpListFieldDescription => Get(nameof(McpListFieldDescription));
    public static string McpSseUrlRequired => Get(nameof(McpSseUrlRequired));
    public static string McpStdioCommandRequired => Get(nameof(McpStdioCommandRequired));
    public static string SkillsDescription => Get(nameof(SkillsDescription));
    public static string SkillsListDescription => Get(nameof(SkillsListDescription));
    public static string SkillsInstallDescription => Get(nameof(SkillsInstallDescription));
    public static string SkillsUninstallDescription => Get(nameof(SkillsUninstallDescription));
    public static string SkillsPathArgumentDescription => Get(nameof(SkillsPathArgumentDescription));
    public static string SkillsNameArgumentDescription => Get(nameof(SkillsNameArgumentDescription));
    public static string SkillsListEmpty => Get(nameof(SkillsListEmpty));
    public static string SkillsListFieldName => Get(nameof(SkillsListFieldName));
    public static string SkillsListFieldDescription => Get(nameof(SkillsListFieldDescription));
    public static string SkillManifestMissing => Get(nameof(SkillManifestMissing));
    public static string SkillManifestInvalid => Get(nameof(SkillManifestInvalid));
    public static string ConfigDescription => Get(nameof(ConfigDescription));
    public static string ConfigProviderDescription => Get(nameof(ConfigProviderDescription));
    public static string ConfigModelDescription => Get(nameof(ConfigModelDescription));
    public static string ConfigLanguageDescription => Get(nameof(ConfigLanguageDescription));
    public static string ConfigLanguagePrompt => Get(nameof(ConfigLanguagePrompt));
    public static string ConfigLanguageAuto => Get(nameof(ConfigLanguageAuto));
    public static string ConfigLanguageEnglish => Get(nameof(ConfigLanguageEnglish));
    public static string ConfigLanguageChinese => Get(nameof(ConfigLanguageChinese));
    public static string ConfigSelectPrimaryModel => Get(nameof(ConfigSelectPrimaryModel));
    public static string ConfigSaved => Get(nameof(ConfigSaved));
    public static string ConfigMenuNavigationHint => Get(nameof(ConfigMenuNavigationHint));
    public static string ConfigProviderManagementTitle => Get(nameof(ConfigProviderManagementTitle));
    public static string ConfigAddProvider => Get(nameof(ConfigAddProvider));
    public static string ConfigEditProvider => Get(nameof(ConfigEditProvider));
    public static string ConfigDeleteProvider => Get(nameof(ConfigDeleteProvider));
    public static string ConfigProviderNamePrompt => Get(nameof(ConfigProviderNamePrompt));
    public static string ConfigSelectAdapter => Get(nameof(ConfigSelectAdapter));
    public static string ConfigAdapterOpenAi => Get(nameof(ConfigAdapterOpenAi));
    public static string ConfigAdapterOpenAiResponse => Get(nameof(ConfigAdapterOpenAiResponse));
    public static string ConfigAdapterAnthropic => Get(nameof(ConfigAdapterAnthropic));
    public static string ConfigAdapterGemini => Get(nameof(ConfigAdapterGemini));
    public static string ConfigApiKeyPrompt => Get(nameof(ConfigApiKeyPrompt));
    public static string ConfigBaseUrlOptionalPrompt => Get(nameof(ConfigBaseUrlOptionalPrompt));
    public static string ConfigSelectProviderToEdit => Get(nameof(ConfigSelectProviderToEdit));
    public static string ConfigApiKeyKeepPrompt => Get(nameof(ConfigApiKeyKeepPrompt));
    public static string ConfigSelectProviderToDelete => Get(nameof(ConfigSelectProviderToDelete));
    public static string ConfigModelManagementTitle => Get(nameof(ConfigModelManagementTitle));
    public static string ConfigAddModel => Get(nameof(ConfigAddModel));
    public static string ConfigEditModel => Get(nameof(ConfigEditModel));
    public static string ConfigDeleteModel => Get(nameof(ConfigDeleteModel));
    public static string ConfigModelReferencePrompt => Get(nameof(ConfigModelReferencePrompt));
    public static string ConfigModelIdPrompt => Get(nameof(ConfigModelIdPrompt));
    public static string ConfigMaxTokensOptionalPrompt => Get(nameof(ConfigMaxTokensOptionalPrompt));
    public static string ConfigContextWindowOptionalPrompt => Get(nameof(ConfigContextWindowOptionalPrompt));
    public static string ConfigSelectModelToEdit => Get(nameof(ConfigSelectModelToEdit));
    public static string ConfigSelectModelToDelete => Get(nameof(ConfigSelectModelToDelete));
    public static string ConfigNoModels => Get(nameof(ConfigNoModels));
    public static string ConfigConfigureSecondaryModelPrompt => Get(nameof(ConfigConfigureSecondaryModelPrompt));
    public static string ConfigSelectSecondaryModel => Get(nameof(ConfigSelectSecondaryModel));
    public static string ConfigConfigureVisionModelPrompt => Get(nameof(ConfigConfigureVisionModelPrompt));
    public static string ConfigSelectVisionModel => Get(nameof(ConfigSelectVisionModel));
    public static string ConfigVisionModelSetFormat => Get(nameof(ConfigVisionModelSetFormat));

    // Chat Command
    public static string ChatDescription => Get(nameof(ChatDescription));
    public static string ChatSessionOption => Get(nameof(ChatSessionOption));
    public static string ChatContinueOption => Get(nameof(ChatContinueOption));
    public static string ChatConfigRequiredHint => Get(nameof(ChatConfigRequiredHint));
    public static string ChatGoodbye => Get(nameof(ChatGoodbye));
    public static string ChatContextCleared => Get(nameof(ChatContextCleared));
    public static string ChatModelUsageHint => Get(nameof(ChatModelUsageHint));
    public static string ChatSlashCommandModelDescription => Get(nameof(ChatSlashCommandModelDescription));
    public static string ChatSlashCommandCompactDescription => Get(nameof(ChatSlashCommandCompactDescription));
    public static string ChatSlashCommandClearDescription => Get(nameof(ChatSlashCommandClearDescription));
    public static string ChatSlashCommandExitDescription => Get(nameof(ChatSlashCommandExitDescription));
    public static string ChatSlashCommandQuitDescription => Get(nameof(ChatSlashCommandQuitDescription));
    public static string ChatAvailableModels => Get(nameof(ChatAvailableModels));
    public static string ChatCurrentModelMarker => Get(nameof(ChatCurrentModelMarker));
    public static string ChatNothingToCompact => Get(nameof(ChatNothingToCompact));
    public static string ChatAskUserYes => Get(nameof(ChatAskUserYes));
    public static string ChatAskUserNo => Get(nameof(ChatAskUserNo));
    public static string ChatAskUserMultiSelectTitle => Get(nameof(ChatAskUserMultiSelectTitle));
    public static string ChatAskUserNoSelection => Get(nameof(ChatAskUserNoSelection));
    public static string ChatAskUserSelectTitle => Get(nameof(ChatAskUserSelectTitle));
    public static string ToolPermissionProceedTitle => Get(nameof(ToolPermissionProceedTitle));
    public static string ToolPermissionAllow => Get(nameof(ToolPermissionAllow));
    public static string ToolPermissionAllowAlways => Get(nameof(ToolPermissionAllowAlways));
    public static string ToolPermissionReject => Get(nameof(ToolPermissionReject));
    public static string ChatWelcomeExitHint => Get(nameof(ChatWelcomeExitHint));
    public static string ChatWelcomeClearHint => Get(nameof(ChatWelcomeClearHint));
    public static string ChatWelcomeInputHint => Get(nameof(ChatWelcomeInputHint));
    public static string ChatTokenUsageLabel => Get(nameof(ChatTokenUsageLabel));
    public static string ChatInterruptedTitle => Get(nameof(ChatInterruptedTitle));
    public static string ChatInterruptedHint => Get(nameof(ChatInterruptedHint));
    public static string ChatThinkingInitial => Get(nameof(ChatThinkingInitial));

    public static string ConfigGetDescription => Get(nameof(ConfigGetDescription));
    public static string ConfigGetKeyArgumentDescription => Get(nameof(ConfigGetKeyArgumentDescription));
    public static string ConfigSetDescription => Get(nameof(ConfigSetDescription));
    public static string ConfigSetKeyArgumentDescription => Get(nameof(ConfigSetKeyArgumentDescription));
    public static string ConfigSetValueArgumentDescription => Get(nameof(ConfigSetValueArgumentDescription));
    public static string ConfigUnknownKeyFormat => Get(nameof(ConfigUnknownKeyFormat));
    public static string ConfigUnsupportedSetKeyFormat => Get(nameof(ConfigUnsupportedSetKeyFormat));
    public static string ConfigValueSetFormat => Get(nameof(ConfigValueSetFormat));
    public static string ConfigValueRequiredFormat => Get(nameof(ConfigValueRequiredFormat));
    public static string ConfigInvalidLanguageFormat => Get(nameof(ConfigInvalidLanguageFormat));
    public static string ConfigInvalidIntFormat => Get(nameof(ConfigInvalidIntFormat));
    public static string ConfigInvalidBoolFormat => Get(nameof(ConfigInvalidBoolFormat));
    public static string ConfigProviderListDescription => Get(nameof(ConfigProviderListDescription));
    public static string ConfigProviderGetDescription => Get(nameof(ConfigProviderGetDescription));
    public static string ConfigProviderAddDescription => Get(nameof(ConfigProviderAddDescription));
    public static string ConfigProviderSetDescription => Get(nameof(ConfigProviderSetDescription));
    public static string ConfigProviderRemoveDescription => Get(nameof(ConfigProviderRemoveDescription));
    public static string ConfigProviderNotFoundFormat => Get(nameof(ConfigProviderNotFoundFormat));
    public static string ConfigProviderExistsFormat => Get(nameof(ConfigProviderExistsFormat));
    public static string ConfigProviderInUseFormat => Get(nameof(ConfigProviderInUseFormat));
    public static string ConfigAdapterInvalidFormat => Get(nameof(ConfigAdapterInvalidFormat));
    public static string ConfigModelListDescription => Get(nameof(ConfigModelListDescription));
    public static string ConfigModelGetDescription => Get(nameof(ConfigModelGetDescription));
    public static string ConfigModelAddDescription => Get(nameof(ConfigModelAddDescription));
    public static string ConfigModelSetDescription => Get(nameof(ConfigModelSetDescription));
    public static string ConfigModelRemoveDescription => Get(nameof(ConfigModelRemoveDescription));
    public static string ConfigModelKeyNotFoundFormat => Get(nameof(ConfigModelKeyNotFoundFormat));
    public static string ConfigModelKeyExistsFormat => Get(nameof(ConfigModelKeyExistsFormat));
    public static string ConfigModelKeyInvalidFormat => Get(nameof(ConfigModelKeyInvalidFormat));
    public static string ConfigModelReferencedFormat => Get(nameof(ConfigModelReferencedFormat));
    public static string ConfigApiKeyRequired => Get(nameof(ConfigApiKeyRequired));
    public static string ConfigApiKeyEnvMissingFormat => Get(nameof(ConfigApiKeyEnvMissingFormat));
    public static string CommonProviderNameArgumentDescription => Get(nameof(CommonProviderNameArgumentDescription));
    public static string CommonModelKeyArgumentDescription => Get(nameof(CommonModelKeyArgumentDescription));
    public static string CommonAdapterOptionDescription => Get(nameof(CommonAdapterOptionDescription));
    public static string CommonBaseUrlOptionDescription => Get(nameof(CommonBaseUrlOptionDescription));
    public static string CommonApiKeyOptionDescription => Get(nameof(CommonApiKeyOptionDescription));
    public static string CommonApiKeyEnvOptionDescription => Get(nameof(CommonApiKeyEnvOptionDescription));
    public static string CommonModelIdOptionDescription => Get(nameof(CommonModelIdOptionDescription));
    public static string CommonMaxTokensOptionDescription => Get(nameof(CommonMaxTokensOptionDescription));
    public static string CommonContextWindowOptionDescription => Get(nameof(CommonContextWindowOptionDescription));
    public static string CommonClearBaseUrlOption => Get(nameof(CommonClearBaseUrlOption));
    public static string CommonClearMaxTokensOption => Get(nameof(CommonClearMaxTokensOption));
    public static string CommonClearContextWindowOption => Get(nameof(CommonClearContextWindowOption));
    public static string CommonExclusiveOptionsFormat => Get(nameof(CommonExclusiveOptionsFormat));

    public static string ProjectDescription => Get(nameof(ProjectDescription));
    public static string ProjectListDescription => Get(nameof(ProjectListDescription));
    public static string ProjectAddDescription => Get(nameof(ProjectAddDescription));
    public static string ProjectOpenDescription => Get(nameof(ProjectOpenDescription));
    public static string ProjectRenameDescription => Get(nameof(ProjectRenameDescription));
    public static string ProjectMoveDescription => Get(nameof(ProjectMoveDescription));
    public static string ProjectRemoveDescription => Get(nameof(ProjectRemoveDescription));
    public static string ProjectJsonOptionDescription => Get(nameof(ProjectJsonOptionDescription));
    public static string ProjectNameOptionDescription => Get(nameof(ProjectNameOptionDescription));
    public static string ProjectPathArgumentDescription => Get(nameof(ProjectPathArgumentDescription));
    public static string ProjectTargetArgumentDescription => Get(nameof(ProjectTargetArgumentDescription));
    public static string ProjectNewPathArgumentDescription => Get(nameof(ProjectNewPathArgumentDescription));

    public static string ChatWorkdirOption => Get(nameof(ChatWorkdirOption));
    public static string ChatWorkdirSessionConflict => Get(nameof(ChatWorkdirSessionConflict));
    public static string SessionsListProjectOption => Get(nameof(SessionsListProjectOption));
}
