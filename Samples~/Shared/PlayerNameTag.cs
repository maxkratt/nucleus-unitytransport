using Nucleus.Connections;
using Nucleus.Integrations.Unity.Systems;
using Nucleus.Systems;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Samples
{
    /// <summary>
    /// Draws the number of the player who controls this object above it, and "(you)" beside it on the player's own peer.
    /// </summary>
    /// <remarks>
    /// The number is the controller's Connection id, which every peer already knows, so the tag needs no component of its own. It
    /// adopts the system the object's other behaviour declares.
    /// </remarks>
    [HelpURL("https://github.com/maxkratt/nucleus-unitytransport/blob/master/Samples~/Shared/README.md")]
    public class PlayerNameTag : NucleusBehaviour
    {
        /// <summary>
        /// The skin whose <c>NameTag</c> style draws the tag.
        /// </summary>
        /// <remarks>Left empty, or without that style, the tag draws as a plain box.</remarks>
        [SerializeField]
        [Tooltip("The skin whose NameTag style draws the tag. Leave empty for Unity's default look.")]
        private GUISkin _guiSkin;
        /// <summary>
        /// How far above the object's origin the tag sits, in metres.
        /// </summary>
        [SerializeField]
        [Tooltip("How far above the object's origin the tag sits, in metres.")]
        private float _heightOffset = 1.4f;

        /// <summary>
        /// The camera the tag is placed for, the scene's main camera.
        /// </summary>
        private Camera _camera;
        /// <summary>
        /// The name drawn on the tag, empty while there is none to show.
        /// </summary>
        private string _displayName = string.Empty;
        /// <summary>
        /// The content drawn on the tag, rebuilt only when <see cref="_displayName"/> changes.
        /// </summary>
        private readonly GUIContent _nameContent = new();

        /// <summary>
        /// The skin style the tag draws with.
        /// </summary>
        private const string NameTagStyleName = "NameTag";

        /// <summary>
        /// Finds the camera, then lets the base adopt the system.
        /// </summary>
        /// <remarks>The camera is found first because on a receiving client the system can already be linked when this runs.</remarks>
        protected override void Awake()
        {
            _camera = Camera.main;

            if (_camera == null)
                Debug.LogError($"[{nameof(PlayerNameTag)}] found no main camera, so the tag on [{name}] is not drawn.");

            base.Awake();
        }

        /// <summary>
        /// Shows whatever controller the system already has.
        /// </summary>
        protected override void OnSystemLinked() => RefreshDisplayName();

        /// <summary>
        /// Drops the name, so a pooled object starts its next life without a tag.
        /// </summary>
        protected override void OnSystemUnlinked() => SetDisplayName(string.Empty);

        /// <summary>
        /// Shows the new controller's number.
        /// </summary>
        /// <param name="previousControllerConnection">The previous controlling Connection, or null.</param>
        /// <param name="currentControllerConnection">The current controlling Connection, or null.</param>
        protected override void OnControllerChanged(Connection previousControllerConnection, Connection currentControllerConnection) => RefreshDisplayName();

        /// <summary>
        /// Draws the tag above the object.
        /// </summary>
        private void OnGUI()
        {
            if (_displayName.Length == 0 || _camera == null)
                return;

            Vector3 screenPoint = _camera.WorldToScreenPoint(transform.position + Vector3.up * _heightOffset);

            // Behind the camera.
            if (screenPoint.z < 0f)
                return;

            GUI.skin = _guiSkin;
            GUIStyle nameTagStyle = GUI.skin.FindStyle(NameTagStyleName) ?? GUI.skin.box;
            Vector2 tagSize = nameTagStyle.CalcSize(_nameContent);
            // GUI space grows downwards from the top, where screen space grows upwards from the bottom.
            Rect tagRect = new(screenPoint.x - tagSize.x * 0.5f, Screen.height - screenPoint.y - tagSize.y, tagSize.x, tagSize.y);
            GUI.Label(tagRect, _nameContent, nameTagStyle);
        }

        /// <summary>
        /// Shows the controller's number, and "(you)" when this peer's client is the controller.
        /// </summary>
        private void RefreshDisplayName()
        {
            uint controllerConnectionId = NetworkSystem.ControllerConnectionId;

            if (controllerConnectionId == NetworkSystem.UnsetId)
            {
                SetDisplayName(string.Empty);

                return;
            }

            SetDisplayName(IsController(ControllerType.Client) ? $"Player {controllerConnectionId} (you)" : $"Player {controllerConnectionId}");
        }

        /// <summary>
        /// Sets the name the tag draws.
        /// </summary>
        /// <param name="displayName">The name, or empty to hide the tag.</param>
        private void SetDisplayName(string displayName)
        {
            _displayName = displayName;
            _nameContent.text = displayName;
        }
    }
}
