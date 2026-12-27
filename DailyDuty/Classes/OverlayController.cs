using FFXIVClientStructs.FFXIV.Client.UI;
using KamiToolKit;
using KamiToolKit.Classes;
using KamiToolKit.Extensions;
using KamiToolKit.Nodes;

namespace DailyDuty.Classes;

public unsafe class OverlayController : NameplateAddonController {
	public static SimpleOverlayNode? OverlayContainerNode { get; set; }

	// 待辦與計時器的設定由登入處理器先讀（DailyDutyPlugin.OnLogin），不在這裡讀：
	// 節點延到下一幀才建，設定視窗在登入那一幀就要用到設定。
	public OverlayController() : base(Service.PluginInterface) {
		OnAttach += AttachNodes;
		OnDetach += DetachNodes;
	}

	private void AttachNodes(AddonNamePlate* addon) {
		OverlayContainerNode = new SimpleOverlayNode {
			Size = addon->AtkUnitBase.Size(), 
			IsVisible = true, 
			NodeId = 100000002,
		};
		System.NativeController.AttachNode(OverlayContainerNode, addon->RootNode, NodePosition.AsFirstChild);
		
		System.TimersController.AttachNodes(OverlayContainerNode);
		System.TodoListController.AttachNodes(OverlayContainerNode);
	}

	private void DetachNodes(AddonNamePlate* addon) {
		System.TimersController.DetachNodes();
		System.TodoListController.DetachNodes();
		
		System.NativeController.DetachNode(OverlayContainerNode, () => {
			OverlayContainerNode?.Dispose();
			OverlayContainerNode = null;
		});
	}
}