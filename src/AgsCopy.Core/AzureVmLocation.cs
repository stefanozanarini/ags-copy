namespace AgsCopy.Core;

/// <summary>
/// azvm://subscription-id/resource-group/vm-name: an Azure virtual machine whose managed disks a job
/// backs up from snapshots, reached through Azure Resource Manager with the endpoint's account.
/// </summary>
public sealed record AzureVmLocation(string SubscriptionId, string ResourceGroup, string VmName)
{
    public static AzureVmLocation? TryParse(string? path)
    {
        if (!PathUtil.IsAzureVm(path)) return null;
        var parts = path!.Trim()[PathUtil.AzureVmScheme.Length..].Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || !Guid.TryParse(parts[0], out _)) return null;
        // Resource group: letters, digits, '-', '_', '.', '(' and ')'; a VM: letters, digits, '-', '_' and '.'.
        if (!parts[1].All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '(' or ')')) return null;
        if (!parts[2].All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')) return null;
        // The VM's name is its folder in the destination: "..", or a name ending in '.', would not stay inside.
        if (!PathUtil.IsPlainName(parts[2])) return null;
        return new AzureVmLocation(parts[0].ToLowerInvariant(), parts[1], parts[2]);
    }

    /// <summary>The ARM id of the resource group: snapshots go there, next to the VM.</summary>
    public string ResourceGroupId => $"/subscriptions/{SubscriptionId}/resourceGroups/{ResourceGroup}";

    public string VmId => ResourceGroupId + "/providers/Microsoft.Compute/virtualMachines/" + VmName;

    /// <summary>"srv-app01 (rg-prod)" for people.</summary>
    public string Describe() => $"{VmName} ({ResourceGroup})";

    public override string ToString() => $"{PathUtil.AzureVmScheme}{SubscriptionId}/{ResourceGroup}/{VmName}";
}
