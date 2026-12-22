#if NUCLEUS_UNITY_TRANSPORT
using System;
using Nucleus.Connections;
using Nucleus.Managers.Transports;
using UnityEditor;
using UnityEngine;

namespace Nucleus.Integrations.UnityTransport.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="NucleusUnityTransport"/>. A status box heads it, tinted by state. Settings follow under Connection
    /// and Session headers, with the timeouts in a collapsed Advanced section. While playing the settings are greyed out, since they
    /// were read at start, and a running server shows how clients reach it, with a button that copies its port.
    /// </summary>
    [CustomEditor(typeof(NucleusUnityTransport))]
    [CanEditMultipleObjects]
    public class NucleusUnityTransportEditor : UnityEditor.Editor
    {
        /// <summary>
        /// The status line's text, rebuilt when play mode changes and, while playing, at each runtime refresh.
        /// </summary>
        private string _statusText = string.Empty;
        /// <summary>
        /// The colour of the status line's dot.
        /// </summary>
        private Color _statusColor;
        /// <summary>
        /// The editor time, in seconds, at which the runtime readout is next refreshed.
        /// </summary>
        private double _nextRuntimeRefreshSeconds;
        /// <summary>
        /// The label of the row naming how clients reach this peer's server, or empty while no server runs.
        /// </summary>
        private string _serverRowLabel = string.Empty;
        /// <summary>
        /// The value of that row: the server's port, or the state of its Relay allocation.
        /// </summary>
        private string _serverRowText = string.Empty;
        /// <summary>
        /// What the row's Copy button copies, or <see langword="null"/> when there is nothing a client could paste.
        /// </summary>
        private string _serverRowCopyText;
        /// <summary>
        /// The text of the row showing this peer's client connection to its server, or empty while the client has no driver connection to read.
        /// </summary>
        private string _connectionRowText = string.Empty;
        /// <summary>
        /// The fill of the version pill: a dark wash that reads on any tint.
        /// </summary>
        private static readonly Color StatusPillColor = new(0f, 0f, 0f, 0.25f);
        /// <summary>
        /// The status dot while the transport is running.
        /// </summary>
        private static readonly Color RunningColor = new(0.35f, 0.75f, 0.4f);
        /// <summary>
        /// The status dot while the transport is idle.
        /// </summary>
        private static readonly Color IdleColor = new(0.55f, 0.55f, 0.55f);
        /// <summary>
        /// The version of Unity Transport this package is built against, shown in the status box.
        /// </summary>
        private const string UnityTransportVersionText = "Unity Transport 6.6.0";
        /// <summary>
        /// The bytes in one kilobyte (1,024 bytes), the unit the client packet limit is entered in.
        /// </summary>
        private const uint KilobyteBytes = 1024U;
        /// <summary>
        /// The session key prefix that records whether each section is expanded, followed by the section's title.
        /// </summary>
        private const string SectionExpandedSessionKeyPrefix = "Nucleus.UnityTransport.TransportSection.";
        /// <summary>
        /// The gap between a unit and the right edge of its field.
        /// </summary>
        private const float UnitPadding = 4f;
        /// <summary>
        /// The width of the foldout arrow, where a section's title starts.
        /// </summary>
        private const float FoldoutArrowWidth = 15f;
        /// <summary>
        /// The space above each group's header.
        /// </summary>
        private const float GroupSpacing = 6f;
        /// <summary>
        /// The diameter of the status line's dot.
        /// </summary>
        private const float StatusDotSize = 8f;
        /// <summary>
        /// The width of the server row's Copy button.
        /// </summary>
        private const float CopyButtonWidth = 48f;
        /// <summary>
        /// The height of the status box.
        /// </summary>
        private const float StatusBoxHeight = 26f;
        /// <summary>
        /// The height of the version pill inside the status box.
        /// </summary>
        private const float StatusPillHeight = 16f;
        /// <summary>
        /// The corner radius of the status box.
        /// </summary>
        private const float StatusCornerRadius = 4f;
        /// <summary>
        /// The space inside the status box around its dot, text and pill.
        /// </summary>
        private const float StatusPadding = 8f;
        /// <summary>
        /// How strongly the state's colour tints the status box.
        /// </summary>
        private const float StatusFillAlpha = 0.12f;
        /// <summary>
        /// How strongly the state's colour draws the status box's border.
        /// </summary>
        private const float StatusBorderAlpha = 0.35f;
        /// <summary>
        /// How often, in seconds, the status box and the server row are refreshed while playing.
        /// </summary>
        private const double RuntimeRefreshIntervalSeconds = 0.25d;

        /// <inheritdoc/>
        public override void OnInspectorGUI()
        {
            using (new EditorGUI.DisabledScope(true))
                EditorGUILayout.PropertyField(serializedObject.FindProperty("m_Script"));

            DrawStatusBox();
            DrawServerRow();

            serializedObject.Update();

            if (Application.isPlaying)
                EditorGUILayout.HelpBox("Settings were read when the transport started, and Unity discards changes made while playing. Edit them in edit mode.", MessageType.None);

            using (new EditorGUI.DisabledScope(Application.isPlaying))
            {
                DrawConnectionGroup();
                DrawSessionGroup();
                DrawAdvancedSection();
            }

            serializedObject.ApplyModifiedProperties();
        }

        /// <summary>
        /// Builds the status line and starts the runtime refresh.
        /// </summary>
        private void OnEnable()
        {
            RefreshStatus();

            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.update += OnRuntimeRefreshDue;
        }

        /// <summary>
        /// Stops the runtime refresh.
        /// </summary>
        private void OnDisable()
        {
            EditorApplication.update -= OnRuntimeRefreshDue;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        }

        /// <summary>
        /// Rebuilds the status box and the server row as play mode starts or ends.
        /// </summary>
        /// <param name="playModeStateChange">The change.</param>
        private void OnPlayModeStateChanged(PlayModeStateChange playModeStateChange)
        {
            RefreshStatus();
            RefreshServerRow();
            Repaint();
        }

        /// <summary>
        /// Refreshes the status box and the server row a few times a second while playing.
        /// </summary>
        /// <remarks>The role and the Relay allocation change with no event this inspector can hear, so they are read on a clock, as any live readout is.</remarks>
        private void OnRuntimeRefreshDue()
        {
            if (!Application.isPlaying || EditorApplication.timeSinceStartup < _nextRuntimeRefreshSeconds)
                return;

            _nextRuntimeRefreshSeconds = EditorApplication.timeSinceStartup + RuntimeRefreshIntervalSeconds;

            RefreshStatus();
            RefreshServerRow();
            Repaint();
        }

        /// <summary>
        /// Draws the status box: a rounded box tinted by state, holding a dot, the state, and the Unity Transport version in a pill at the right.
        /// </summary>
        private void DrawStatusBox()
        {
            EditorGUILayout.Space(2f);

            Rect boxRect = EditorGUILayout.GetControlRect(false, StatusBoxHeight);

            if (Event.current.type is EventType.Repaint)
            {
                Color fillColor = new(_statusColor.r, _statusColor.g, _statusColor.b, StatusFillAlpha);
                Color borderColor = new(_statusColor.r, _statusColor.g, _statusColor.b, StatusBorderAlpha);

                GUI.DrawTexture(boxRect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, fillColor, 0f, StatusCornerRadius);
                GUI.DrawTexture(boxRect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, borderColor, 1f, StatusCornerRadius);
            }

            Rect dotRect = new(boxRect.x + StatusPadding, boxRect.y + (boxRect.height - StatusDotSize) / 2f, StatusDotSize, StatusDotSize);

            GUI.DrawTexture(dotRect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, _statusColor, 0f, StatusDotSize / 2f);

            GUIContent versionGuiContent = new(UnityTransportVersionText);
            Vector2 versionSize = EditorStyles.miniLabel.CalcSize(versionGuiContent);
            float pillWidth = versionSize.x + StatusPadding * 2f;
            Rect pillRect = new(boxRect.xMax - pillWidth - StatusPadding / 2f, boxRect.y + (boxRect.height - StatusPillHeight) / 2f, pillWidth, StatusPillHeight);

            GUI.DrawTexture(pillRect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, StatusPillColor, 0f, StatusPillHeight / 2f);
            GUI.Label(new Rect(pillRect.x + StatusPadding, pillRect.y, versionSize.x, pillRect.height), versionGuiContent, EditorStyles.miniLabel);

            EditorGUI.LabelField(new Rect(dotRect.xMax + StatusPadding, boxRect.y, boxRect.width - (dotRect.xMax - boxRect.x) - StatusPadding * 2f - pillWidth, boxRect.height), _statusText);
            EditorGUILayout.Space(2f);
        }

        /// <summary>
        /// Builds the status line's text and colour from what the transport runs while playing.
        /// </summary>
        private void RefreshStatus()
        {
            if (!Application.isPlaying || target is not NucleusUnityTransport { Transport: UnityTransportSockets unityTransportSockets })
            {
                _statusText = Application.isPlaying ? "Not added to a running CoreManager" : "Ready to start";
                _statusColor = IdleColor;

                return;
            }

            TransportManager transportManager = unityTransportSockets.CoreManager.TransportManager;
            bool isServerStarted = transportManager.IsServerStarted;
            bool isClientStarted = transportManager.IsClientStarted;

            if (!isServerStarted && !isClientStarted)
            {
                _statusText = $"Unity Transport idle · {unityTransportSockets.Addressing}";
                _statusColor = IdleColor;

                return;
            }

            string roleText = isServerStarted && isClientStarted ? "hosting" : isServerStarted ? "server" : "client";

            _statusText = $"Unity Transport running · {unityTransportSockets.Addressing} · {roleText}";
            _statusColor = RunningColor;
        }

        /// <summary>
        /// Draws the Connection group: the addressing, the fields it decides, and the security settings.
        /// </summary>
        private void DrawConnectionGroup()
        {
            SerializedProperty addressingSerializedProperty = serializedObject.FindProperty("_addressing");
            bool isRelay = !addressingSerializedProperty.hasMultipleDifferentValues && addressingSerializedProperty.intValue == (int)UnityTransportAddressing.Relay;
            bool isWebSocket = !addressingSerializedProperty.hasMultipleDifferentValues && addressingSerializedProperty.intValue is (int)UnityTransportAddressing.WebSocket or (int)UnityTransportAddressing.UdpAndWebSocket;

            DrawHeader("Connection");
            EditorGUILayout.PropertyField(addressingSerializedProperty);

            using (new EditorGUI.IndentLevelScope())
            {
                if (!isRelay)
                {
                    SerializedProperty remoteAddressSerializedProperty = serializedObject.FindProperty("_remoteAddress");

                    EditorGUILayout.PropertyField(remoteAddressSerializedProperty, new GUIContent("Remote Address", remoteAddressSerializedProperty.tooltip));
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("_port"));
                    EditorGUILayout.PropertyField(serializedObject.FindProperty("_bindAddress"));

                    if (isWebSocket)
                        EditorGUILayout.PropertyField(serializedObject.FindProperty("_webSocketPath"));
                }
            }

            if (isRelay)
            {
                EditorGUILayout.HelpBox("Relay connects through the allocation the game hands over from code: set RelayServerData on this component before starting. Unity Services, sign-in and allocation are the game's own, and the Relay data decides the address, the port and the security.", MessageType.None);

                return;
            }

            DrawSecuritySection();
        }

        /// <summary>
        /// Draws the collapsed Security section with the PEM settings that make a server and a client secure.
        /// </summary>
        private void DrawSecuritySection()
        {
            SerializedProperty serverCertificatePemSerializedProperty = serializedObject.FindProperty("_serverCertificatePem");
            SerializedProperty serverPrivateKeyPemSerializedProperty = serializedObject.FindProperty("_serverPrivateKeyPem");
            SerializedProperty serverCommonNameSerializedProperty = serializedObject.FindProperty("_serverCommonName");
            SerializedProperty caCertificatePemSerializedProperty = serializedObject.FindProperty("_caCertificatePem");
            bool isServerCertificateSet = serverCertificatePemSerializedProperty.stringValue.Length > 0;
            bool isServerPrivateKeySet = serverPrivateKeyPemSerializedProperty.stringValue.Length > 0;
            bool isServerSecure = isServerCertificateSet && isServerPrivateKeySet;
            bool isClientSecure = serverCommonNameSerializedProperty.stringValue.Length > 0;
            string securitySummary = isServerSecure && isClientSecure ? "Server and client" : isServerSecure ? "Server" : isClientSecure ? "Client" : "Off";

            EditorGUILayout.Space(GroupSpacing);

            if (!DrawSection("Security", securitySummary, isExpandedByDefault: false))
                return;

            using (new EditorGUI.IndentLevelScope())
            {
                DrawTextArea(serverCertificatePemSerializedProperty, "Server Certificate");
                DrawTextArea(serverPrivateKeyPemSerializedProperty, "Server Private Key");
                EditorGUILayout.PropertyField(serverCommonNameSerializedProperty, new GUIContent("Server Common Name", serverCommonNameSerializedProperty.tooltip));
                DrawTextArea(caCertificatePemSerializedProperty, "CA Certificate");
            }

            EditorGUILayout.HelpBox("A server with both a certificate and a private key is secure: DTLS over UDP, TLS over WebSocket. A client with a common name is secure and checks the server's certificate against it. Clients are not authenticated.", MessageType.None);

            if (isServerCertificateSet != isServerPrivateKeySet && !serverCertificatePemSerializedProperty.hasMultipleDifferentValues && !serverPrivateKeyPemSerializedProperty.hasMultipleDifferentValues)
                EditorGUILayout.HelpBox("Only one of the server certificate and the private key is set, so the server stays plain. Set both, or clear the other.", MessageType.Warning);
        }

        /// <summary>
        /// Draws the Session group: who may join and what a client may send.
        /// </summary>
        private void DrawSessionGroup()
        {
            SerializedProperty maximumConnectionsSerializedProperty = serializedObject.FindProperty("_maximumConnections");

            DrawHeader("Session");
            EditorGUILayout.PropertyField(maximumConnectionsSerializedProperty);

            // Corrected only while the selection agrees, so one object's value is never written over the others.
            if (!maximumConnectionsSerializedProperty.hasMultipleDifferentValues && maximumConnectionsSerializedProperty.uintValue < NucleusUnityTransport.MaximumConnectionsFloor)
                maximumConnectionsSerializedProperty.uintValue = NucleusUnityTransport.MaximumConnectionsFloor;

            DrawKilobyteField(serializedObject.FindProperty("_maximumClientPacketBytes"), "Maximum Client Packet", "KB");
        }

        /// <summary>
        /// Draws the collapsed Advanced section with the connecting and idle timeouts.
        /// </summary>
        private void DrawAdvancedSection()
        {
            SerializedProperty connectingTimeoutSecondsSerializedProperty = serializedObject.FindProperty("_connectingTimeoutSeconds");
            SerializedProperty idleTimeoutSecondsSerializedProperty = serializedObject.FindProperty("_idleTimeoutSeconds");
            int connectingSeconds = connectingTimeoutSecondsSerializedProperty.intValue;
            string advancedSummary = $"{(connectingSeconds == 0 ? idleTimeoutSecondsSerializedProperty.intValue : connectingSeconds)} s / {idleTimeoutSecondsSerializedProperty.intValue} s";

            EditorGUILayout.Space(GroupSpacing);

            if (!DrawSection("Advanced", advancedSummary, isExpandedByDefault: false))
                return;

            using (new EditorGUI.IndentLevelScope())
            {
                DrawPropertyFieldWithUnit(connectingTimeoutSecondsSerializedProperty, "Connecting Timeout", "s");
                DrawPropertyFieldWithUnit(idleTimeoutSecondsSerializedProperty, "Idle Timeout", "s");
            }
        }

        /// <summary>
        /// Reads how clients reach this peer's server, for the row under the status box.
        /// </summary>
        private void RefreshServerRow()
        {
            _serverRowLabel = string.Empty;
            _serverRowText = string.Empty;
            _serverRowCopyText = null;
            _connectionRowText = string.Empty;

            if (!Application.isPlaying || target is not NucleusUnityTransport { Transport: UnityTransportSockets unityTransportSockets })
                return;

            if (unityTransportSockets.CoreManager.TransportManager.TryGetServerConnection(out Connection serverConnection) && unityTransportSockets.TryGetConnectionStatus(serverConnection, out UnityTransportConnectionStatus connectionStatus))
                _connectionRowText = $"{connectionStatus.LatencyMilliseconds} ms (min {connectionStatus.MinimumLatencyMilliseconds}, max {connectionStatus.MaximumLatencyMilliseconds}) · {connectionStatus.ReliablePacketsResent} resent · {connectionStatus.QueuedReliableBytes} B queued";

            if (!unityTransportSockets.CoreManager.TransportManager.IsServerStarted)
                return;

            if (unityTransportSockets.Addressing is UnityTransportAddressing.Relay)
            {
                _serverRowLabel = "Relay";
                _serverRowText = unityTransportSockets.ServerSocket.IsRelayAllocationEstablished ? "Allocation established" : "Waiting for the allocation";

                return;
            }

            // Clients need this machine's public IP address, which only the network knows, so only the port is shown.
            ushort port = unityTransportSockets.Configuration.ServerPort;
            string protocolText = unityTransportSockets.Addressing switch
            {
                UnityTransportAddressing.WebSocket => "WebSocket",
                UnityTransportAddressing.UdpAndWebSocket => "UDP and WebSocket",
                _ => "UDP"
            };

            _serverRowLabel = "Server's Port";
            _serverRowText = $"{protocolText} {port}";
            _serverRowCopyText = port.ToString();
        }

        /// <summary>
        /// Draws, while the client has a link to its server, that link's live status, and, while a server runs, the row naming how clients reach it, with a button that copies its port.
        /// </summary>
        private void DrawServerRow()
        {
            if (_connectionRowText.Length > 0)
                EditorGUILayout.LabelField("Connection to Server", _connectionRowText);

            if (_serverRowLabel.Length == 0)
                return;

            Rect rowRect = EditorGUILayout.GetControlRect();
            float buttonWidth = _serverRowCopyText is null ? 0f : CopyButtonWidth + 4f;

            EditorGUI.LabelField(new Rect(rowRect.x, rowRect.y, rowRect.width - buttonWidth, rowRect.height), _serverRowLabel, _serverRowText);

            if (_serverRowCopyText is not null && GUI.Button(new Rect(rowRect.xMax - CopyButtonWidth, rowRect.y, CopyButtonWidth, rowRect.height), "Copy", EditorStyles.miniButton))
                EditorGUIUtility.systemCopyBuffer = _serverRowCopyText;
        }

        /// <summary>
        /// Draws a group's header in bold.
        /// </summary>
        /// <param name="title">The group's name.</param>
        private static void DrawHeader(string title)
        {
            EditorGUILayout.Space(GroupSpacing);
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
        }

        /// <summary>
        /// Draws a section's title as a bold foldout, with its summary in the value column while it is collapsed.
        /// </summary>
        /// <param name="title">The section's name, which also keys its stored state.</param>
        /// <param name="summary">A one-line reading of the section's values.</param>
        /// <param name="isExpandedByDefault">Whether the section starts expanded before anyone has toggled it.</param>
        /// <returns><see langword="true"/> when the section is expanded and its contents should be drawn.</returns>
        private static bool DrawSection(string title, string summary, bool isExpandedByDefault = true)
        {
            string sessionKey = $"{SectionExpandedSessionKeyPrefix}{title}";
            bool isExpanded = SessionState.GetBool(sessionKey, isExpandedByDefault);
            Rect rowRect = EditorGUILayout.GetControlRect();
            bool isNowExpanded = EditorGUI.Foldout(rowRect, isExpanded, GUIContent.none, toggleOnLabelClick: true);
            Rect titleRect = new(rowRect.x + FoldoutArrowWidth, rowRect.y, EditorGUIUtility.labelWidth - FoldoutArrowWidth, rowRect.height);

            EditorGUI.LabelField(titleRect, title, EditorStyles.boldLabel);

            if (!isNowExpanded)
                EditorGUI.LabelField(new Rect(rowRect.x + EditorGUIUtility.labelWidth + 2f, rowRect.y, rowRect.width - EditorGUIUtility.labelWidth - 2f, rowRect.height), summary, EditorStyles.miniLabel);

            if (isNowExpanded != isExpanded)
                SessionState.SetBool(sessionKey, isNowExpanded);

            return isNowExpanded;
        }

        /// <summary>
        /// Draws a string property as a multi-line text area under its own label.
        /// </summary>
        /// <param name="serializedProperty">The string property to draw.</param>
        /// <param name="label">The label, used in place of the property's name.</param>
        private static void DrawTextArea(SerializedProperty serializedProperty, string label)
        {
            EditorGUILayout.LabelField(new GUIContent(label, serializedProperty.tooltip));
            EditorGUI.BeginProperty(Rect.zero, GUIContent.none, serializedProperty);
            EditorGUI.showMixedValue = serializedProperty.hasMultipleDifferentValues;
            EditorGUI.BeginChangeCheck();

            string text = EditorGUILayout.TextArea(serializedProperty.stringValue);

            if (EditorGUI.EndChangeCheck())
                serializedProperty.stringValue = text;

            EditorGUI.showMixedValue = false;
            EditorGUI.EndProperty();
        }

        /// <summary>
        /// Draws a property under its own label, with its unit at the right of the field.
        /// </summary>
        /// <param name="serializedProperty">The property to draw.</param>
        /// <param name="label">The label, used in place of the property's name.</param>
        /// <param name="unit">The unit, such as "s".</param>
        private static void DrawPropertyFieldWithUnit(SerializedProperty serializedProperty, string label, string unit)
        {
            Rect rowRect = EditorGUILayout.GetControlRect();

            EditorGUI.PropertyField(rowRect, serializedProperty, new GUIContent(label, serializedProperty.tooltip));
            DrawUnit(rowRect, unit);
        }

        /// <summary>
        /// Draws a byte count entered in kilobytes, with its unit at the right of the field.
        /// </summary>
        /// <param name="bytesSerializedProperty">The <see cref="uint"/> property holding the count in bytes.</param>
        /// <param name="label">The label, used in place of the property's name.</param>
        /// <param name="unit">The unit, such as "KB".</param>
        private static void DrawKilobyteField(SerializedProperty bytesSerializedProperty, string label, string unit)
        {
            Rect rowRect = EditorGUILayout.GetControlRect();

            using (EditorGUI.PropertyScope propertyScope = new(rowRect, new GUIContent(label, bytesSerializedProperty.tooltip), bytesSerializedProperty))
            {
                EditorGUI.BeginChangeCheck();
                EditorGUI.showMixedValue = bytesSerializedProperty.hasMultipleDifferentValues;

                long kilobytes = EditorGUI.LongField(rowRect, propertyScope.content, bytesSerializedProperty.uintValue / KilobyteBytes);

                EditorGUI.showMixedValue = false;

                if (EditorGUI.EndChangeCheck())
                    bytesSerializedProperty.uintValue = (uint)Math.Clamp(kilobytes, 0L, uint.MaxValue / KilobyteBytes) * KilobyteBytes;
            }

            DrawUnit(rowRect, unit);
        }

        /// <summary>
        /// Draws a unit at the right of a field already drawn in a row.
        /// </summary>
        /// <param name="rowRect">The row the field was drawn in.</param>
        /// <param name="unit">The unit.</param>
        private static void DrawUnit(Rect rowRect, string unit)
        {
            GUIContent unitGuiContent = new(unit);
            float unitWidth = EditorStyles.miniLabel.CalcSize(unitGuiContent).x;

            GUI.Label(new Rect(rowRect.xMax - unitWidth - UnitPadding, rowRect.y, unitWidth, rowRect.height), unitGuiContent, EditorStyles.miniLabel);
        }
    }
}
#else
using UnityEditor;

namespace Nucleus.Integrations.UnityTransport.Editor
{
    /// <summary>
    /// Inspector presentation for <see cref="NucleusUnityTransport"/> while Unity Transport is not available: an error naming the cause above the settings.
    /// </summary>
    [CustomEditor(typeof(NucleusUnityTransport))]
    [CanEditMultipleObjects]
    public class NucleusUnityTransportEditor : UnityEditor.Editor
    {
        /// <inheritdoc/>
        public override void OnInspectorGUI()
        {
            EditorGUILayout.HelpBox(NucleusUnityTransport.UnityTransportMissingText, MessageType.Error);

            DrawDefaultInspector();
        }
    }
}
#endif
