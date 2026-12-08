# Domain model

## Identities and conversations

A persona is a simulated user. The desktop client selects a **sending identity** and a **bot account** independently. The sending identity acts in the workspace with its own group memberships and roles. The bot account owns the protocol session and determines which events a connected bot receives.

A conversation is identified by its scene (friend, group or temporary), the bot account ID and the peer ID. Two bots in the same group share its roster but have separate conversation histories. A message records its sender, conversation, content segments and sequence number. [Chat and membership types](../src/Asuka.Core/Models/Entities.cs) · [Message model](../src/Asuka.Core/Models/Message.cs)

## Groups and requests

A group membership links a persona to a group and carries its role and mute state. Owners appoint administrators. Owners and administrators can moderate members below their own role. The desktop roster uses the sending identity for these decisions. An incoming join request identifies the applicant, target group and reviewing bot account. Approving it changes membership and records the decision. [Platform service](../src/Asuka.Core/Services/PlatformService.cs)
