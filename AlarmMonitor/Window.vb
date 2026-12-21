Imports MySql.Data.MySqlClient
Imports OpenPop.Mime
Imports OpenPop.Pop3
Imports System.Globalization
Imports System.Text
Imports System.Text.RegularExpressions
Imports AlarmMonitorLib


Public Class Window
    Public MysqlConn As MySqlConnection
    Public ini As New AlarmMonitorLib.IniFile
    Public error_state As Boolean
    Public testMode, useSSL As Boolean
    Public emailHost, emailPort, emailUser, emailPass As String
    Public clockDriftThresholdMinutes As Double = 5.0
    Private isProcessing As Boolean = False

    Private Function dbConnect()
        ' Connect to the MySQL database using settings from AlarmMonitor.ini
        MysqlConn = New MySqlConnection()
        MysqlConn.ConnectionString = "server=" & ini.GetKeyValue("DatabaseSettings", "DBHost") & ";user id=" & ini.GetKeyValue("DatabaseSettings", "DBUser") & ";password=" & ini.GetKeyValue("DatabaseSettings", "DBPass") & ";database=" & ini.GetKeyValue("DatabaseSettings", "DBName")
        lblDBStatus.Text = "Connecting..."
        Try
            MysqlConn.Open()
            lblDBStatus.Text = "Connected"
        Catch ex As MySqlException
            WriteToEventLog(ex.Message)
            lblDBStatus.Text = "Unable to Connect"
        End Try
        Return Nothing
    End Function

    Private Function dbClose()
        ' Close and dispose of the MySQL database connection
        lblDBStatus.Text = "Disconnecting..."
        Try
            If MysqlConn IsNot Nothing Then
                If MysqlConn.State = ConnectionState.Open Then
                    MysqlConn.Close()
                End If
                MysqlConn.Dispose()
            End If
            lblDBStatus.Text = "Disconnected"
        Catch ex As MySqlException
            WriteToEventLog(ex.Message)
        End Try
        Return Nothing
    End Function

    Private Sub logError(ByVal errorMessage As String)
        ' Append a timestamped entry to the errors ListView and resize columns
        Dim itemcol(2) As String
        itemcol(0) = DateTime.Now.ToString
        itemcol(1) = errorMessage
        Dim lvi As New ListViewItem(itemcol)
        lstErrors.Items.Add(lvi)

        lstErrors.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent)
        lstErrors.AutoResizeColumns(ColumnHeaderAutoResizeStyle.HeaderSize)
    End Sub

    Public Function WriteToEventLog(ByVal Entry As String)
        ' Record an error in the UI log and Windows Application event log
        Dim appName As String = "Alarm Monitor"
        Dim eventType As EventLogEntryType = EventLogEntryType.Error
        Dim logName = "Application"

        Dim objEventLog As New EventLog()

        logError(Entry)

        Try
            If Not EventLog.SourceExists(appName) Then
                EventLog.CreateEventSource(appName, logName)
            End If
            objEventLog.Source = appName
            objEventLog.WriteEntry(Entry, eventType)
            Return True
        Catch Ex As Exception
            Return False
        End Try
    End Function

    Private Sub Window_Load(sender As Object, e As EventArgs) Handles Me.Load
        ' Initialize configuration, database connection, and first processing cycle
        error_state = False
        Dim appPath As String = Application.StartupPath()

        ini.Load(appPath & "\AlarmMonitor.ini")

        If ini.GetKeyValue("ProgramSettings", "Mode") = 0 Then
            testMode = True
        Else
            testMode = False
        End If

        Dim driftSetting As String = ini.GetKeyValue("ProgramSettings", "ClockDriftThresholdMinutes")
        Dim parsedDrift As Double
        If Double.TryParse(driftSetting, NumberStyles.Any, CultureInfo.InvariantCulture, parsedDrift) AndAlso parsedDrift >= 0 Then
            clockDriftThresholdMinutes = parsedDrift
        End If

        emailHost = ini.GetKeyValue("EmailSettings", "host")
        emailPort = ini.GetKeyValue("EmailSettings", "port")
        emailUser = ini.GetKeyValue("EmailSettings", "username")
        emailPass = ini.GetKeyValue("EmailSettings", "password")
        useSSL = Boolean.Parse(ini.GetKeyValue("EmailSettings", "ssl"))

        dbConnect()

        timerAction()
    End Sub

    Private Sub Window_FormClosing(sender As Object, e As FormClosingEventArgs) Handles Me.FormClosing
        dbClose()
    End Sub

    Private Sub Button1_Click(sender As Object, e As EventArgs) Handles btnProcess.Click
        timerAction()
    End Sub

    Private Function getReferenceEmailTime(ByVal pmessage As Message) As DateTime
        ' Prefer ARC-Seal or Received transit timestamps over the message Date header to reduce clock skew
        Try
            If pmessage IsNot Nothing AndAlso pmessage.Headers IsNot Nothing AndAlso pmessage.Headers.UnknownHeaders IsNot Nothing Then
                Dim arcValues As String() = pmessage.Headers.UnknownHeaders.GetValues("ARC-Seal")
                If arcValues IsNot Nothing AndAlso arcValues.Length > 0 Then
                    Dim tMatch As Match = Regex.Match(arcValues(arcValues.Length - 1), "\bt=(\d{10,})\b")
                    If tMatch.Success Then
                        Dim unixSeconds As Long
                        If Long.TryParse(tMatch.Groups(1).Value, unixSeconds) Then
                            Return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime
                        End If
                    End If
                End If

                Dim receivedValues As String() = pmessage.Headers.UnknownHeaders.GetValues("Received")
                If receivedValues IsNot Nothing AndAlso receivedValues.Length > 0 Then
                    Dim lastReceived As String = receivedValues(receivedValues.Length - 1)
                    Dim semiIdx As Integer = lastReceived.LastIndexOf(";"c)
                    Dim datePart As String = If(semiIdx >= 0, lastReceived.Substring(semiIdx + 1).Trim(), lastReceived.Trim())
                    Dim parsedReceived As DateTimeOffset
                    If DateTimeOffset.TryParse(datePart, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, parsedReceived) Then
                        Return parsedReceived.LocalDateTime
                    End If
                End If
            End If
        Catch
        End Try

        Try
            If pmessage IsNot Nothing AndAlso pmessage.Headers IsNot Nothing Then
                Dim parsedSent As DateTimeOffset
                If DateTimeOffset.TryParse(pmessage.Headers.Date, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, parsedSent) Then
                    Return parsedSent.LocalDateTime
                End If
                If pmessage.Headers.DateSent <> DateTime.MinValue Then
                    Return pmessage.Headers.DateSent.ToLocalTime()
                End If
            End If
        Catch
        End Try

        Return DateTime.Now
    End Function

    Private Sub checkClockDrift(ByVal store As String, ByVal alarmTime As DateTime, ByVal referenceTime As DateTime)
        ' Compute controller-minus-email drift in minutes and upsert the latest row for the store
        Dim driftMinutes As Double = (alarmTime - referenceTime).TotalMinutes

        Try
            If MysqlConn IsNot Nothing AndAlso MysqlConn.State = ConnectionState.Open Then
                Using cmd As New MySqlCommand(
                    "INSERT INTO `controller_clock_drift` (`store`, `controller_time`, `email_time`, `drift_minutes`, `updated_at`) " &
                    "VALUES (@store, @ctrlTime, @emailTime, @drift, @updated) " &
                    "ON DUPLICATE KEY UPDATE `controller_time` = VALUES(`controller_time`), `email_time` = VALUES(`email_time`), `drift_minutes` = VALUES(`drift_minutes`), `updated_at` = VALUES(`updated_at`)",
                    MysqlConn)
                    cmd.Parameters.Add("@store", MySqlDbType.VarChar).Value = store
                    cmd.Parameters.Add("@ctrlTime", MySqlDbType.DateTime).Value = alarmTime
                    cmd.Parameters.Add("@emailTime", MySqlDbType.DateTime).Value = referenceTime
                    cmd.Parameters.Add("@drift", MySqlDbType.Double).Value = driftMinutes
                    cmd.Parameters.Add("@updated", MySqlDbType.DateTime).Value = DateTime.Now
                    cmd.ExecuteNonQuery()
                End Using
            End If
        Catch ex As Exception
            WriteToEventLog(ex.Message)
        End Try

        If Math.Abs(driftMinutes) >= clockDriftThresholdMinutes Then
            Dim direction As String = If(driftMinutes > 0, "ahead", "behind")
            WriteToEventLog(String.Format(
                CultureInfo.InvariantCulture,
                "Clock drift detected for {0}: controller time {1:yyyy-MM-dd HH:mm:ss} is {2:F1} min {3} email time {4:yyyy-MM-dd HH:mm:ss}.",
                store,
                alarmTime,
                Math.Abs(driftMinutes),
                direction,
                referenceTime
            ))
        End If
    End Sub

    Private Sub parseMessage(ByVal pmessage As Message)
        ' Split incoming alarm email into individual controller messages and parse each entry
        Dim subject As String = pmessage.Headers.Subject.ToString
        Dim msgText As String = Encoding.Default.GetString(pmessage.MessagePart.Body)
        Dim referenceTime As DateTime = getReferenceEmailTime(pmessage)
        Dim seperator As String = "------------------------------------------------"

        Dim alarmMessages() As String = Split(msgText, seperator, , CompareMethod.Text)
        If alarmMessages.Length > 0 Then
            Dim filteredMessages As New List(Of String)
            For i = 0 To alarmMessages.Length - 1
                If Not String.IsNullOrWhiteSpace(alarmMessages(i)) Then
                    filteredMessages.Add(alarmMessages(i).Trim)
                End If
            Next

            If filteredMessages.Count = 0 Then
                Exit Sub
            End If
            Dim store As String = ""

            For Each key In ini.GetSection("Stores").Keys
                If subject.Contains(key.Name) Then
                    store = key.value
                    Exit For
                End If
            Next

            For Each msg As String In filteredMessages
                Dim rack_name, alarm_type, alarm_unit, alarm_value, alarm_time_string As String
                Dim end_pos, prev_endpos As Integer
                Dim alarm_cleared As Boolean

                end_pos = 0
                prev_endpos = 0
                Try
                    Dim m As Match = Regex.Match(msg, "(Rack|System|HVAC|Misc)[^\n]*", RegexOptions.None)
                    end_pos = m.Index + m.Length
                    rack_name = m.Value
                Catch ex As Exception
                    rack_name = ""
                End Try
                Try
                    Dim m As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "[\n][^\n]*", RegexOptions.None)
                    prev_endpos = end_pos
                    end_pos = m.Index + m.Length + prev_endpos
                    alarm_type = m.Value
                Catch ex As Exception
                    alarm_type = ""
                End Try
                Try
                    If alarm_type.Contains("Offline") Then
                        Dim m As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "[\n][^\n]*", RegexOptions.None)
                        prev_endpos = end_pos
                        end_pos = m.Index + m.Length + prev_endpos
                        alarm_unit = m.Value
                        Dim m2 As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "[\n][^\n]*", RegexOptions.None)
                        prev_endpos = end_pos
                        end_pos = m2.Index + m2.Length + prev_endpos
                        alarm_unit = alarm_unit & FormatAddress(m2.Value)
                        alarm_unit = Regex.Replace(alarm_unit, "[\r\n]+", "").Trim()
                    Else
                        Dim m As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "[\n][^\n]*", RegexOptions.None)
                        prev_endpos = end_pos
                        end_pos = m.Index + m.Length + prev_endpos
                        alarm_unit = m.Value
                    End If
                Catch ex As Exception
                    alarm_unit = ""
                End Try
                Try
                    If msg.Substring(end_pos, msg.Length - end_pos).Contains("at") Then
                        Dim m As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "Alarm occurred: (.+?(?=at|\n))", RegexOptions.None)
                        prev_endpos = end_pos
                        alarm_time_string = m.Groups(1).Value
                    ElseIf msg.Substring(end_pos, msg.Length - end_pos).Contains("when") Then
                        Dim m As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "Alarm occurred: (.+?(?=when|\n))", RegexOptions.None)
                        prev_endpos = end_pos
                        alarm_time_string = m.Groups(1).Value
                    Else
                        Dim m As Match = Regex.Match(msg.Substring(end_pos, msg.Length - end_pos), "Alarm occurred: (.+?(?=\n))", RegexOptions.None)
                        prev_endpos = end_pos
                        alarm_time_string = m.Groups(1).Value
                    End If
                Catch ex As Exception
                    alarm_time_string = ""
                End Try
                Try
                    If msg.Substring(prev_endpos, msg.Length - prev_endpos).Contains("psi") Then
                        Dim m As Match = Regex.Match(msg.Substring(prev_endpos, msg.Length - prev_endpos), "at (([^psi]*)psi)", RegexOptions.None)
                        alarm_value = m.Groups(1).Value
                    ElseIf msg.Substring(prev_endpos, msg.Length - prev_endpos).Contains("when") Then
                        Dim m As Match = Regex.Match(msg.Substring(prev_endpos, msg.Length - prev_endpos), "when (Off|On)", RegexOptions.None)
                        alarm_value = m.Groups(1).Value
                    ElseIf msg.Substring(prev_endpos, msg.Length - prev_endpos).Contains("%") Then
                        Dim m As Match = Regex.Match(msg.Substring(prev_endpos, msg.Length - prev_endpos), "at (([^%]*)%)", RegexOptions.None)
                        alarm_value = m.Groups(1).Value
                    Else
                        Dim m As Match = Regex.Match(msg.Substring(prev_endpos, msg.Length - prev_endpos), "at (([^F]*)F)", RegexOptions.None)
                        alarm_value = m.Groups(1).Value
                    End If
                Catch ex As Exception
                    alarm_value = ""
                End Try
                Try
                    If Regex.IsMatch(msg.Substring(prev_endpos, msg.Length - prev_endpos), "Alarm cleared", RegexOptions.None) Then
                        alarm_cleared = True
                    Else
                        alarm_cleared = False
                    End If
                Catch ex As Exception
                    alarm_cleared = False
                End Try

                dbInsert(store, rack_name.Trim, alarm_type.Trim, alarm_unit.Trim, alarm_time_string.Trim, alarm_value.Trim, alarm_cleared, referenceTime)
            Next
        End If
    End Sub

    Function FormatAddress(ByVal m2 As String) As String
        ' Normalize and strip the Addr: prefix and trailing periods from offline alarm addresses
        If String.IsNullOrWhiteSpace(m2) Then
            Return String.Empty
        End If

        Dim normalized As String = Regex.Replace(m2, "^[\r\n\s]+", "")
        Dim cleaned As String = Regex.Replace(normalized, "^Addr:\s*", "", RegexOptions.IgnoreCase)

        Return cleaned.TrimEnd("."c)
    End Function

    Private Sub dbInsert(ByVal store As String, ByVal rack_name As String, ByVal alarm_type As String, ByVal alarm_unit As String, ByVal alarm_time_string As String, ByVal alarm_value As String, ByVal alarm_cleared As Boolean, ByVal referenceTime As DateTime)
        ' Insert or clear active alarm records and evaluate controller clock drift
        If alarm_unit.Contains("'") Then
            alarm_unit = alarm_unit.Replace("'", "")
        End If
        Try
            Dim dt As DataSet
            Using chkCmd As New MySqlCommand("SELECT `alarm_id` FROM `alarms` WHERE store = @store AND alarm_unit = @unit AND alarm_cleared = 0", MysqlConn)
                chkCmd.Parameters.Add("@store", MySqlDbType.VarChar).Value = store
                chkCmd.Parameters.Add("@unit", MySqlDbType.VarChar).Value = alarm_unit
                Using adapter As New MySqlDataAdapter(chkCmd)
                    dt = New DataSet()
                    adapter.Fill(dt)
                End Using
            End Using

            If dt.Tables(0).Rows.Count = 0 Then
                Dim parsedAlarmTime As DateTime = DateTime.Parse(alarm_time_string)
                Using command As New MySqlCommand
                    command.Connection = MysqlConn
                    command.CommandText = "INSERT INTO alarms(store, rack_name, alarm_type, alarm_unit, alarm_time, alarm_value, alarm_cleared, alarm_ack) VALUES(@store, @rack, @type, @unit, @time, @value, @cleared, @cleared)"
                    command.Parameters.Add("@store", MySqlDbType.TinyText).Value = store
                    command.Parameters.Add("@rack", MySqlDbType.TinyText).Value = rack_name
                    command.Parameters.Add("@type", MySqlDbType.TinyText).Value = alarm_type
                    command.Parameters.Add("@unit", MySqlDbType.TinyText).Value = alarm_unit
                    command.Parameters.Add("@time", MySqlDbType.DateTime).Value = DateTime.Parse(alarm_time_string)
                    command.Parameters.Add("@value", MySqlDbType.TinyText).Value = alarm_value
                    command.Parameters.Add("@cleared", MySqlDbType.Int16).Value = Convert.ToInt32(alarm_cleared)
                    command.ExecuteNonQuery()
                End Using

                checkClockDrift(store, parsedAlarmTime, referenceTime)
                storeInput(alarm_unit, store)
            ElseIf dt.Tables(0).Rows.Count = 1 Then
                If alarm_cleared Then
                    Using command As New MySqlCommand()
                        command.Connection = MysqlConn
                        command.CommandText = "UPDATE `alarms` SET alarm_cleared = 1 WHERE store = @store AND alarm_unit = @unit"
                        command.Parameters.Add("@store", MySqlDbType.VarChar).Value = store
                        command.Parameters.Add("@unit", MySqlDbType.VarChar).Value = alarm_unit
                        command.ExecuteNonQuery()
                    End Using
                End If
            End If
        Catch ex As Exception
            WriteToEventLog(ex.Message)
            error_state = True
        End Try
    End Sub

    Private Sub storeInput(ByVal inputName As String, ByVal storeName As String)
        ' Ensure the alarm input is registered in alarm_inputs
        Try
            Dim dt As DataSet
            Using chkCmd As New MySqlCommand("SELECT alarm_input_id FROM alarm_inputs WHERE input_name = @input AND input_store = @store", MysqlConn)
                chkCmd.Parameters.Add("@input", MySqlDbType.VarChar).Value = inputName
                chkCmd.Parameters.Add("@store", MySqlDbType.VarChar).Value = storeName
                Using adapter As New MySqlDataAdapter(chkCmd)
                    dt = New DataSet()
                    adapter.Fill(dt)
                End Using
            End Using
            If dt.Tables(0).Rows.Count = 0 Then
                Using command As New MySqlCommand()
                    command.Connection = MysqlConn
                    command.CommandText = "INSERT INTO alarm_inputs(input_name, input_store) VALUES(@input, @store)"
                    command.Parameters.Add("@input", MySqlDbType.VarString).Value = inputName
                    command.Parameters.Add("@store", MySqlDbType.VarString).Value = storeName
                    command.ExecuteNonQuery()
                End Using
            End If
        Catch ex As Exception
            WriteToEventLog(ex.Message)
        End Try
    End Sub

    Private Function getMessages()
        ' Fetch all messages from the POP3 mailbox
        Try
            Dim p3client As Pop3Client = New Pop3Client
            Dim msgCount As Integer = 0
            Dim allMessages As List(Of Message)

            Using p3client
                p3client.Connect(emailHost, Integer.Parse(emailPort), useSSL)
                p3client.Authenticate(emailUser, emailPass)
                msgCount = p3client.GetMessageCount
                allMessages = New List(Of Message)(msgCount)
                For i = 1 To msgCount
                    allMessages.Add(p3client.GetMessage(i))
                Next
                p3client.Disconnect()
            End Using
            Return allMessages
        Catch ex As Exception
            WriteToEventLog(ex.Message)
            Dim allMessages As New List(Of Message)
            Return allMessages
        End Try
    End Function

    Private Sub deleteMessages()
        ' Delete all messages from the POP3 mailbox
        Try
            Dim p3client As Pop3Client = New Pop3Client

            Using p3client
                p3client.Connect(emailHost, Integer.Parse(emailPort), useSSL)
                p3client.Authenticate(emailUser, emailPass)

                p3client.DeleteAllMessages()

                p3client.Disconnect()
            End Using
        Catch ex As Exception
            WriteToEventLog(ex.Message)
        End Try
    End Sub

    Private Sub deleteMessage(ByVal msgNumber As String)
        ' Delete a single message from the POP3 mailbox by sequence number
        Try
            Dim p3client As Pop3Client = New Pop3Client

            Using p3client
                p3client.Connect(emailHost, Integer.Parse(emailPort), useSSL)
                p3client.Authenticate(emailUser, emailPass)

                p3client.DeleteMessage(msgNumber)

                p3client.Disconnect()
            End Using
        Catch ex As Exception
            WriteToEventLog(ex.Message)
        End Try
    End Sub

    Private Function loadSQL(ByVal query As String)
        ' Execute a SQL query and return the results in a DataSet
        Using command As New MySqlCommand(query, MysqlConn)
            Using adapter As New MySqlDataAdapter(command)
                Dim dt As New DataSet
                adapter.Fill(dt)
                Return dt
            End Using
        End Using
    End Function

    Private Sub processTimer_Tick(sender As Object, e As EventArgs) Handles processTimer.Tick
        timerAction()
    End Sub

    Private Sub timerAction()
        ' Poll POP3 for new alarms, process them, and refresh UI lists
        If isProcessing Then Exit Sub
        isProcessing = True

        Try
            If Not testMode Then
                If MysqlConn.State = ConnectionState.Open Then
                    Try
                        Dim messageList As List(Of Message) = getMessages()
                        For Each pmessage As Message In messageList
                            parseMessage(pmessage)
                        Next

                        If messageList.Count > 0 AndAlso Not error_state Then
                            deleteMessages()
                        End If

                        lblLastProcess.Text = "Last Processed: " + DateAndTime.Now.ToString
                        getCurrentAlarms()
                        getLastTestAlarms()
                    Catch ex As Exception
                        WriteToEventLog(ex.Message)
                    End Try

                Else
                    Try
                        dbClose()
                        dbConnect()
                    Catch ex As Exception
                        WriteToEventLog(ex.Message)
                    End Try
                End If
            Else
                getCurrentAlarms()
                getLastTestAlarms()
            End If
        Finally
            error_state = False
            isProcessing = False
        End Try
    End Sub

    Private Sub getCurrentAlarms()
        ' Populate the active alarms ListView from MySQL
        If MysqlConn.State = ConnectionState.Open Then
            lstCurAlarms.Items.Clear()

            Dim dt As DataSet = loadSQL("SELECT `store`, `rack_name`, `alarm_type`, `alarm_unit`, `alarm_time`, `alarm_value`, `alarm_ack` FROM `alarms` WHERE alarm_cleared = 0")
            lblCurAlarms.Text = "Current Alarms: " + dt.Tables(0).Rows.Count.ToString

            For z = 0 To dt.Tables(0).Rows.Count - 1
                Dim itemcol(7) As String
                For y = 0 To 6
                    If y = 6 Then
                        If dt.Tables(0).Rows(z)(y).ToString = "True" Then
                            itemcol(y) = "Yes"
                        Else
                            itemcol(y) = "No"
                        End If
                    Else
                        itemcol(y) = dt.Tables(0).Rows(z)(y).ToString
                    End If
                Next
                Dim lvi As New ListViewItem(itemcol)
                lstCurAlarms.Items.Add(lvi)
            Next
            lstCurAlarms.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent)
            lstCurAlarms.AutoResizeColumns(ColumnHeaderAutoResizeStyle.HeaderSize)
        End If
    End Sub

    Private Sub getLastTestAlarms()
        ' Populate the last test alarm ListView with clock drift and highlight stale or drifted stores
        If MysqlConn.State = ConnectionState.Open Then
            lstTestAlarms.Items.Clear()

            Dim query As String = "SELECT t.`store`, t.`last_alarm_time`, d.`drift_minutes` " &
                                "FROM `alarm_last_test` t " &
                                "LEFT JOIN `controller_clock_drift` d ON d.`store` = t.`store`"
            Dim dt As DataSet = loadSQL(query)

            For z = 0 To dt.Tables(0).Rows.Count - 1
                Dim itemcol(2) As String

                itemcol(0) = dt.Tables(0).Rows(z)("store").ToString()

                Dim alarmTime As DateTime
                Dim isOlderThan26Hours As Boolean = False

                If DateTime.TryParse(dt.Tables(0).Rows(z)("last_alarm_time").ToString(), alarmTime) Then
                    itemcol(1) = alarmTime.ToString("MM/dd/yyyy h:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture)

                    If (DateTime.Now - alarmTime).TotalHours > 26 Then
                        isOlderThan26Hours = True
                    End If
                Else
                    itemcol(1) = dt.Tables(0).Rows(z)("last_alarm_time").ToString()
                End If

                Dim driftValue As Double
                Dim isDriftExceeded As Boolean = False
                Dim rawDrift As Object = dt.Tables(0).Rows(z)("drift_minutes")

                If rawDrift IsNot DBNull.Value AndAlso Double.TryParse(rawDrift.ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, driftValue) Then
                    itemcol(2) = driftValue.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) & " min"
                    If Math.Abs(driftValue) > clockDriftThresholdMinutes Then
                        isDriftExceeded = True
                    End If
                Else
                    itemcol(2) = "N/A"
                End If

                Dim lvi As New ListViewItem(itemcol)

                If isOlderThan26Hours OrElse isDriftExceeded Then
                    lvi.ForeColor = Color.Red
                End If

                lstTestAlarms.Items.Add(lvi)
            Next

            lstTestAlarms.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent)
            lstTestAlarms.AutoResizeColumns(ColumnHeaderAutoResizeStyle.HeaderSize)
        End If
    End Sub
End Class